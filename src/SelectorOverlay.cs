using System.Runtime.InteropServices;

namespace Recorder;

internal sealed class SelectorResult
{
    public bool Cancelled { get; set; } = true;
    public Rectangle VirtualRect { get; set; }
    public string WindowTitle { get; set; } = string.Empty;
    public string Mode { get; set; } = "region";

    /// <summary>
    /// Set only when a whole window was picked. The WGC backend captures the window itself
    /// rather than the screen region it occupies; ddagrab has no use for it.
    /// </summary>
    public IntPtr Hwnd { get; set; }

    /// <summary>
    /// Set by a record-monitor hotkey when a fullscreen window fills that monitor: no on-screen
    /// readout. It opens over the captured area, and a window on top of a game in exclusive
    /// fullscreen is what can drop it out of exclusive mode - what those hotkeys exist to avoid.
    /// </summary>
    public bool NoHud { get; set; }
}

/// <summary>
/// A copy of the whole virtual desktop, taken the moment the hotkey is pressed. The selector
/// draws over it, and a screenshot of a region or a menu is cropped from it, because by the
/// time the selection is made anything transient - a menu, a tooltip, a hover state - has been
/// closed by the selector taking the focus. Owned by the UI thread: GDI DCs are not shared.
/// </summary>
internal sealed class FrozenScreen : IDisposable
{
    private readonly IntPtr _dc, _bmp, _old;

    public Rectangle Bounds { get; }
    public IntPtr Dc => _dc;

    /// <summary>
    /// The pointer at the same moment, kept apart from the image: the selector draws its own,
    /// and a second, frozen one in the backdrop would only confuse. Freed with the screen
    /// unless taken over with <see cref="DetachCursor"/>.
    /// </summary>
    public CursorSnapshot? Cursor { get; private set; }

    /// <summary>Hands the cursor over to a caller that outlives this screen, and its freeing too.</summary>
    public CursorSnapshot? DetachCursor()
    {
        var c = Cursor;
        Cursor = null;
        return c;
    }

    public FrozenScreen()
    {
        Cursor = CursorSnapshot.Take();
        Bounds = Native.VirtualScreen;
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        try
        {
            _dc = Native.CreateCompatibleDC(screen);
            _bmp = Native.CreateCompatibleBitmap(screen, Bounds.Width, Bounds.Height);
            _old = Native.SelectObject(_dc, _bmp);
            _ = Native.BitBlt(_dc, 0, 0, Bounds.Width, Bounds.Height, screen, Bounds.X, Bounds.Y,
                              Native.SRCCOPY | Native.CAPTUREBLT);
        }
        finally { _ = Native.ReleaseDC(IntPtr.Zero, screen); }
    }

    /// <summary>A virtual-desktop rectangle of the frozen image, as tightly packed BGRA.</summary>
    public Shot Crop(Rectangle virt)
    {
        var r = Rectangle.Intersect(virt, Bounds);
        if (r.Width <= 0 || r.Height <= 0)
            throw new InvalidOperationException("the selection is outside the captured screen");

        var header = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = r.Width,
            biHeight = -r.Height,   // top-down, as Shot expects
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Native.BI_RGB,
        };
        IntPtr dc = Native.CreateCompatibleDC(_dc);
        IntPtr dib = Native.CreateDIBSection(_dc, ref header, Native.DIB_RGB_COLORS, out IntPtr bits,
                                             IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            Native.DeleteDC(dc);
            throw new InvalidOperationException($"could not allocate a {r.Width}x{r.Height} image");
        }
        IntPtr old = Native.SelectObject(dc, dib);
        try
        {
            _ = Native.BitBlt(dc, 0, 0, r.Width, r.Height, _dc, r.X - Bounds.X, r.Y - Bounds.Y,
                              Native.SRCCOPY);
            Native.GdiFlush();
            var bgra = new byte[r.Width * r.Height * 4];
            Marshal.Copy(bits, bgra, 0, bgra.Length);
            return new Shot(bgra, r.Width, r.Height);
        }
        finally
        {
            _ = Native.SelectObject(dc, old);
            _ = Native.DeleteObject(dib);
            _ = Native.DeleteDC(dc);
        }
    }

    private bool _disposed;

    public void Dispose()
    {
        Cursor?.Dispose();
        Cursor = null;
        if (_disposed || _dc == IntPtr.Zero) return;
        _disposed = true;
        _ = Native.SelectObject(_dc, _old);
        _ = Native.DeleteObject(_bmp);
        _ = Native.DeleteDC(_dc);
    }
}

/// <summary>
/// Fullscreen selector. Hovering outlines the window under the cursor, a click takes that
/// window, a drag takes the rectangle. Click versus drag is decided by movement distance, not
/// by timing.
///
/// Everything is drawn with GDI. The dimming that used to be an alpha SolidBrush is now one
/// AlphaBlend of a 1x1 black bitmap stretched over the region, which is the same arithmetic the
/// GDI+ brush was doing and costs a fraction as much.
/// </summary>
internal sealed class SelectorOverlay : NativeWindow
{
    private readonly List<WindowInfo> _windows;
    private readonly Rectangle _virt;
    private readonly int _clickThreshold;
    private readonly bool _showLabel;
    private readonly byte _dimAlpha;

    private readonly IntPtr _shotDc;   // the caller's FrozenScreen; not ours to free
    private readonly IntPtr _dimDc, _dimBmp, _dimOld;
    private readonly IntPtr _font, _cross;
    private readonly IntPtr _labelBrush;

    private WindowInfo? _hover;
    private bool _pressed, _dragging, _closed;
    private Point _anchor, _cursor;
    private Rectangle _lastSel = Rectangle.Empty;
    private Rectangle _lastInvalidated = Rectangle.Empty;

    public SelectorResult Result { get; } = new();

    public SelectorOverlay(Config cfg, List<WindowInfo> windows, FrozenScreen frozen)
    {
        _windows = windows;
        _virt = frozen.Bounds;
        _clickThreshold = Math.Max(0, cfg.Selector.ClickThresholdPx);
        _showLabel = cfg.Selector.ShowSizeLabel;
        _dimAlpha = (byte)(Math.Clamp(cfg.Selector.Dim, 0.0, 0.9) * 255);

        // A frozen screenshot lets us draw full-opacity guides over a dimmed desktop. Dimming
        // the live window instead would fade the dashed border along with the background.
        _shotDc = frozen.Dc;
        IntPtr screen = Native.GetDC(IntPtr.Zero);

        // One black pixel, stretched by AlphaBlend across whatever needs dimming.
        var header = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = 1,
            biHeight = -1,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Native.BI_RGB,
        };
        _dimDc = Native.CreateCompatibleDC(screen);
        _dimBmp = Native.CreateDIBSection(screen, ref header, Native.DIB_RGB_COLORS,
                                          out IntPtr dimBits, IntPtr.Zero, 0);
        if (dimBits != IntPtr.Zero) Marshal.WriteInt32(dimBits, unchecked((int)0xFF000000));
        _dimOld = Native.SelectObject(_dimDc, _dimBmp);

        _ = Native.ReleaseDC(IntPtr.Zero, screen);

        _font = Native.CreateFontW(-12, 0, 0, 0, Native.FW_NORMAL, 0, 0, 0,
                                   Native.DEFAULT_CHARSET, 0, 0, Native.CLEARTYPE_QUALITY, 0, "Segoe UI");
        _labelBrush = Native.CreateSolidBrush(Native.Rgb(18, 18, 18));
        _cross = Native.LoadCursorW(IntPtr.Zero, Native.IDC_CROSS);

        try
        {
            CreateHandle("HeadlessRecorderSelector", Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW,
                         Native.WS_POPUP, _virt.X, _virt.Y, _virt.Width, _virt.Height, _cross);
        }
        catch
        {
            // The caller's `using` never gets an object to dispose, so free the GDI objects
            // made above here, or they are lost for good.
            FreeGdi();
            throw;
        }
    }

    /// <summary>Shows the overlay and does not return until it is dismissed - the old ShowDialog.</summary>
    public void ShowModal()
    {
        if (Win32.GetCursorPos(out var p)) _cursor = new Point(p.X - _virt.X, p.Y - _virt.Y);
        _hover = WindowList.HitTest(_windows, ToVirtual(_cursor));

        _ = Native.ShowWindow(Handle, Native.SW_SHOW);
        _ = Native.SetForegroundWindow(Handle);
        _ = Native.SetFocus(Handle);
        _ = Native.InvalidateRect(Handle, IntPtr.Zero, false);

        UiLoop.RunModal(() => !_closed);
    }

    private Point ToVirtual(Point client) => new(client.X + _virt.X, client.Y + _virt.Y);
    private Rectangle ToClient(Rectangle v) => new(v.X - _virt.X, v.Y - _virt.Y, v.Width, v.Height);

    /// <summary>
    /// Mouse position is packed into lParam as two SIGNED 16-bit values. They must be read back
    /// as shorts, not masked into ints: on a multi-monitor desktop whose origin is not the
    /// primary display, client coordinates go negative and an unsigned read puts the cursor at
    /// x = 65000.
    /// </summary>
    private static Point PointFromLParam(IntPtr l)
    {
        long v = l.ToInt64();
        return new Point((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF));
    }

    private Rectangle CurrentSelectionClient()
    {
        if (_dragging)
            return Rectangle.FromLTRB(
                Math.Min(_anchor.X, _cursor.X), Math.Min(_anchor.Y, _cursor.Y),
                Math.Max(_anchor.X, _cursor.X), Math.Max(_anchor.Y, _cursor.Y));

        if (_hover != null) return ToClient(_hover.Bounds);

        // Hovering bare desktop highlights the whole display under the cursor.
        var mon = Monitors.ForRect(new Rectangle(ToVirtual(_cursor), new Size(1, 1)));
        return ToClient(mon.Bounds);
    }

    protected override IntPtr OnMessage(uint msg, IntPtr w, IntPtr l, out bool handled)
    {
        handled = true;
        switch (msg)
        {
            case Native.WM_SETCURSOR:
                _ = Native.SetCursor(_cross);
                return 1;

            case Native.WM_ERASEBKGND:
                return 1;

            case Native.WM_PAINT:
                Paint();
                return IntPtr.Zero;

            case Native.WM_MOUSEMOVE:
                OnMouseMove(PointFromLParam(l));
                return IntPtr.Zero;

            case Native.WM_LBUTTONDOWN:
                _pressed = true;
                _anchor = _cursor = PointFromLParam(l);
                return IntPtr.Zero;

            case Native.WM_LBUTTONUP:
                OnMouseUp(PointFromLParam(l));
                return IntPtr.Zero;

            case Native.WM_RBUTTONDOWN:
                Cancel();
                return IntPtr.Zero;

            case Native.WM_KEYDOWN when (w.ToInt64() & 0xFF) == (long)Keys.Escape:
                Cancel();
                return IntPtr.Zero;

            case Native.WM_DESTROY:
                _closed = true;
                return IntPtr.Zero;

            default:
                handled = false;
                return IntPtr.Zero;
        }
    }

    private void OnMouseMove(Point p)
    {
        _cursor = p;

        // Only become a drag once the pointer actually travels, so press-and-hold keeps the
        // window highlight instead of collapsing to a zero-size rubber band.
        if (_pressed && !_dragging
            && (Math.Abs(p.X - _anchor.X) > _clickThreshold || Math.Abs(p.Y - _anchor.Y) > _clickThreshold))
            _dragging = true;

        if (!_pressed)
        {
            var hit = WindowList.HitTest(_windows, ToVirtual(p));
            if (!ReferenceEquals(hit, _hover)) _hover = hit;
        }

        RefreshSelection();
    }

    private void OnMouseUp(Point p)
    {
        if (!_pressed) return;
        _pressed = false;

        if (_dragging)
        {
            _dragging = false;
            var rect = Rectangle.FromLTRB(
                Math.Min(_anchor.X, p.X), Math.Min(_anchor.Y, p.Y),
                Math.Max(_anchor.X, p.X), Math.Max(_anchor.Y, p.Y));

            var atAnchor = WindowList.HitTest(_windows, ToVirtual(_anchor));
            Result.Cancelled = false;
            Result.Mode = "region";
            Result.VirtualRect = new Rectangle(ToVirtual(rect.Location), rect.Size);
            Result.WindowTitle = atAnchor?.Title ?? string.Empty;
        }
        else
        {
            var hit = WindowList.HitTest(_windows, ToVirtual(p));
            Result.Cancelled = false;
            if (hit is { IsMenu: true })
            {
                // No Hwnd: the menu is gone by now, so it is taken by its rectangle.
                Result.Mode = "menu";
                Result.VirtualRect = hit.Bounds;
                Result.WindowTitle = hit.Title;
            }
            else if (hit != null)
            {
                Result.Mode = "window";
                Result.VirtualRect = hit.Bounds;
                Result.WindowTitle = hit.Title;
                Result.Hwnd = hit.Handle;
            }
            else
            {
                // Clicked bare desktop: take the whole display.
                var mon = Monitors.ForRect(new Rectangle(ToVirtual(p), new Size(1, 1)));
                Result.Mode = "display";
                Result.VirtualRect = mon.Bounds;
                Result.WindowTitle = string.Empty;
            }
        }

        Close();
    }

    private void RefreshSelection()
    {
        var sel = CurrentSelectionClient();
        if (sel == _lastSel) return;
        _lastSel = sel;

        // Include room above the rect for the size label.
        var region = Rectangle.Union(Rectangle.Inflate(sel, 8, 8),
                                     new Rectangle(sel.X - 8, sel.Y - 44, Math.Max(1, sel.Width) + 16, 52));
        var invalidate = _lastInvalidated.IsEmpty ? region : Rectangle.Union(_lastInvalidated, region);
        _lastInvalidated = region;

        var rc = Win32.RECT.From(invalidate);
        IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<Win32.RECT>());
        try
        {
            Marshal.StructureToPtr(rc, p, false);
            _ = Native.InvalidateRect(Handle, p, false);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    private void Paint()
    {
        IntPtr dc = Native.BeginPaint(Handle, out var ps);
        try
        {
            int cx = ps.rcPaint.Left, cy = ps.rcPaint.Top;
            int cw = ps.rcPaint.Right - cx, ch = ps.rcPaint.Bottom - cy;
            if (cw <= 0 || ch <= 0) return;

            // Back buffer covers only the invalidated region, which is what keeps a mouse move
            // over a 3440x1440 desktop from re-blitting twenty megabytes.
            IntPtr mem = Native.CreateCompatibleDC(dc);
            IntPtr bmp = Native.CreateCompatibleBitmap(dc, cw, ch);
            IntPtr oldBmp = Native.SelectObject(mem, bmp);

            _ = Native.BitBlt(mem, 0, 0, cw, ch, _shotDc, cx, cy, Native.SRCCOPY);

            var blend = new Native.BLENDFUNCTION
            {
                Op = 0,                              // AC_SRC_OVER
                SourceConstantAlpha = _dimAlpha,
                AlphaFormat = 0,                     // ignore the source alpha channel
            };
            _ = Native.AlphaBlend(mem, 0, 0, cw, ch, _dimDc, 0, 0, 1, 1, blend);

            var sel = CurrentSelectionClient();
            if (sel.Width > 0 && sel.Height > 0)
            {
                // The selected area is redrawn undimmed, which is what makes the target obvious.
                var bright = Rectangle.Intersect(sel, new Rectangle(cx, cy, cw, ch));
                if (bright.Width > 0 && bright.Height > 0)
                    _ = Native.BitBlt(mem, bright.X - cx, bright.Y - cy, bright.Width, bright.Height,
                                  _shotDc, bright.X, bright.Y, Native.SRCCOPY);

                DrawOutline(mem, sel, cx, cy);
                if (_showLabel) DrawLabel(mem, sel, cx, cy);
            }

            _ = Native.BitBlt(dc, cx, cy, cw, ch, mem, 0, 0, Native.SRCCOPY);

            _ = Native.SelectObject(mem, oldBmp);
            _ = Native.DeleteObject(bmp);
            _ = Native.DeleteDC(mem);
        }
        finally
        {
            Native.EndPaint(Handle, ref ps);
        }
    }

    private static void DrawOutline(IntPtr dc, Rectangle sel, int ox, int oy)
    {
        IntPtr hollow = Native.GetStockObject(Native.NULL_BRUSH);
        IntPtr oldBrush = Native.SelectObject(dc, hollow);

        int l = sel.X - ox, t = sel.Y - oy;
        int r = l + Math.Max(1, sel.Width), b = t + Math.Max(1, sel.Height);

        // A dark halo first so the dashes stay legible over bright content, then the dashes.
        // GDI only dashes cosmetic (width 1) pens, so the halo is a plain 3px stroke.
        IntPtr back = Native.CreatePen(Native.PS_SOLID, 3, Native.Rgb(20, 20, 20));
        IntPtr old = Native.SelectObject(dc, back);
        _ = Native.GdiRectangle(dc, l, t, r, b);
        _ = Native.SelectObject(dc, old);
        _ = Native.DeleteObject(back);

        IntPtr dash = Native.CreatePen(Native.PS_DASH, 1, Native.Rgb(255, 255, 255));
        old = Native.SelectObject(dc, dash);
        _ = Native.GdiRectangle(dc, l, t, r, b);
        _ = Native.SelectObject(dc, old);
        _ = Native.DeleteObject(dash);

        _ = Native.SelectObject(dc, oldBrush);
    }

    private void DrawLabel(IntPtr dc, Rectangle sel, int ox, int oy)
    {
        string text = $"{sel.Width} x {sel.Height}";
        if (!_dragging && _hover != null && _hover.Title.Length > 0)
        {
            var t = _hover.Title.Length > 48 ? _hover.Title[..48] + "..." : _hover.Title;
            text = t + "    " + text;
        }

        IntPtr oldFont = Native.SelectObject(dc, _font);
        _ = Native.GetTextExtentPoint32W(dc, text, text.Length, out var size);

        const int pad = 7;
        int bw = size.cx + pad * 2, bh = size.cy + pad;

        int bx = sel.X;
        int by = sel.Y - bh - 6;
        if (by < _virt.Y - oy) by = sel.Y + 6;                  // no room above
        if (bx + bw > _virt.Width) bx = _virt.Width - bw;
        if (bx < 0) bx = 0;

        var box = new Win32.RECT
        {
            Left = bx - ox, Top = by - oy, Right = bx - ox + bw, Bottom = by - oy + bh,
        };
        _ = Native.FillRect(dc, ref box, _labelBrush);

        _ = Native.SetBkMode(dc, Native.TRANSPARENT);
        _ = Native.SetTextColor(dc, Native.Rgb(255, 255, 255));
        _ = Native.TextOutW(dc, bx - ox + pad, by - oy + pad / 2, text, text.Length);

        _ = Native.SelectObject(dc, oldFont);
    }

    private void Cancel()
    {
        Result.Cancelled = true;
        Close();
    }

    private void Close()
    {
        _closed = true;
        if (Handle != IntPtr.Zero) Native.ShowWindow(Handle, Native.SW_HIDE);
    }

    public override void Dispose()
    {
        base.Dispose();
        FreeGdi();
    }

    private bool _gdiFreed;

    private void FreeGdi()
    {
        if (_gdiFreed) return;
        _gdiFreed = true;

        if (_dimDc != IntPtr.Zero)
        {
            _ = Native.SelectObject(_dimDc, _dimOld);
            _ = Native.DeleteObject(_dimBmp);
            _ = Native.DeleteDC(_dimDc);
        }
        if (_font != IntPtr.Zero) Native.DeleteObject(_font);
        if (_labelBrush != IntPtr.Zero) Native.DeleteObject(_labelBrush);
    }
}
