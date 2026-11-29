using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// A small always-on-top readout of what the capture is actually doing, shown only while
/// recording.
///
/// WHY IT IS NOT IN THE RECORDING. SetWindowDisplayAffinity with WDA_EXCLUDEFROMCAPTURE makes
/// DWM omit the window from every capture path - WGC, Desktop Duplication, PrintWindow - while
/// leaving it on the physical screen. If that call fails the HUD does NOT open: a readout that
/// burns itself into the footage is worse than no readout, so this is a hard requirement rather
/// than a nice-to-have. The API needs Windows 10 2004 (19041).
///
/// The window never takes focus and never takes a click: WS_EX_NOACTIVATE keeps it out of the
/// activation chain and WS_EX_TRANSPARENT passes the mouse straight through to the game
/// underneath. Neither is optional - stealing a click mid-fight would be unforgivable in a tool
/// whose entire job is to stay out of the way.
/// </summary>
internal sealed class Hud : NativeWindow
{
    private const int Height = 34;
    private static readonly IntPtr RepaintTimerId = 7;

    private readonly Func<HudState> _read;
    private readonly HudCfg _cfg;
    private HudState _state;

    private readonly IntPtr _font;
    private readonly IntPtr _background;

    private Hud(HudCfg cfg, Func<HudState> read)
    {
        _cfg = cfg;
        _read = read;
        _state = read();

        // A layered, click-through, non-activating tool window: the four styles together are
        // what WinForms was assembling from TopMost + Opacity + ShowWithoutActivation.
        CreateHandle("HeadlessRecorderHud",
                     Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE |
                     Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST,
                     Native.WS_POPUP,
                     0, 0, Math.Max(120, cfg.Width), Height);

        byte alpha = (byte)(Math.Clamp(cfg.Opacity, 0.1, 1.0) * 255);
        _ = Native.SetLayeredWindowAttributes(Handle, 0, alpha, Native.LWA_ALPHA);

        // Negative height is point-ish sizing in device units; 14 matches the old Consolas 10.5pt.
        _font = Native.CreateFontW(-14, 0, 0, 0, Native.FW_BOLD, 0, 0, 0,
                                   Native.DEFAULT_CHARSET, 0, 0, Native.CLEARTYPE_QUALITY, 0,
                                   "Consolas");
        _background = Native.CreateSolidBrush(Native.Rgb(0, 0, 0));
    }

    /// <summary>
    /// Shows the HUD only if it can be hidden from capture. Returns null when it cannot, and the
    /// caller simply goes without - see the class note on why this is not negotiable.
    /// </summary>
    public static Hud? TryShow(HudCfg cfg, Rectangle targetBounds, Func<HudState> read)
    {
        if (!cfg.Enabled) return null;

        Hud? hud = null;
        try
        {
            hud = new Hud(cfg, read);

            if (!Win32.SetWindowDisplayAffinity(hud.Handle, Win32.WDA_EXCLUDEFROMCAPTURE))
            {
                int err = Marshal.GetLastWin32Error();
                Log.Write($"hud: cannot exclude the overlay from capture (error {err}); " +
                          "not showing it rather than recording it");
                hud.Dispose();
                return null;
            }

            hud.PlaceNear(targetBounds);
            _ = Native.ShowWindow(hud.Handle, Native.SW_SHOWNA);   // SHOWNA: show without activating
            _ = Native.SetTimer(hud.Handle, RepaintTimerId, 500, IntPtr.Zero);
            return hud;
        }
        catch (Exception ex)
        {
            Log.Write("hud: could not start: " + ex.Message);
            try { hud?.Dispose(); } catch { }
            return null;
        }
    }

    /// <summary>
    /// Sits just inside the chosen corner of the captured area, so it is where you are already
    /// looking rather than on some other display.
    /// </summary>
    private void PlaceNear(Rectangle bounds)
    {
        if (bounds.Width < 64 || bounds.Height < 64) bounds = Native.PrimaryScreen;

        const int pad = 12;
        int width = Math.Max(120, _cfg.Width);
        var corner = _cfg.Corner ?? string.Empty;

        int x;
        if (corner.Contains("left", StringComparison.OrdinalIgnoreCase))
            x = bounds.Left + pad;
        else if (corner.Contains("right", StringComparison.OrdinalIgnoreCase))
            x = bounds.Right - width - pad;
        else
            x = bounds.Left + (bounds.Width - width) / 2;   // centred, the default

        int y = corner.Contains("bottom", StringComparison.OrdinalIgnoreCase)
            ? bounds.Bottom - Height - pad
            : bounds.Top + pad;

        _ = Native.SetWindowPos(Handle, Native.HWND_TOPMOST, x, y, width, Height,
                            Native.SWP_NOACTIVATE);
    }

    protected override IntPtr OnMessage(uint msg, IntPtr w, IntPtr l, out bool handled)
    {
        switch (msg)
        {
            case Native.WM_TIMER when w == RepaintTimerId:
                _state = _read();
                _ = Native.InvalidateRect(Handle, IntPtr.Zero, false);
                handled = true;
                return IntPtr.Zero;

            // The whole client area is repainted every time, so letting the system erase it
            // first only buys a flash of background.
            case Native.WM_ERASEBKGND:
                handled = true;
                return 1;

            case Native.WM_PAINT:
                Paint();
                handled = true;
                return IntPtr.Zero;

            default:
                handled = false;
                return IntPtr.Zero;
        }
    }

    private void Paint()
    {
        IntPtr dc = Native.BeginPaint(Handle, out var ps);
        try
        {
            _ = Native.GetClientRect(Handle, out var client);
            int w = client.Right - client.Left, h = client.Bottom - client.Top;

            // Drawn into a memory bitmap and blitted once: painting straight to the window DC
            // flickers, which on an overlay that sits over a game reads as a fault.
            IntPtr mem = Native.CreateCompatibleDC(dc);
            IntPtr bmp = Native.CreateCompatibleBitmap(dc, w, h);
            IntPtr oldBmp = Native.SelectObject(mem, bmp);

            var full = new Win32.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            _ = Native.FillRect(mem, ref full, _background);

            // Red dot, then one line. The dot is the only thing that has to read at a glance
            // while something else has your attention.
            IntPtr dotBrush = Native.CreateSolidBrush(_state.Alert
                ? Native.Rgb(255, 200, 60)
                : Native.Rgb(225, 60, 55));
            var dot = new Win32.RECT { Left = 10, Top = h / 2 - 5, Right = 20, Bottom = h / 2 + 5 };
            _ = Native.FillRect(mem, ref dot, dotBrush);
            _ = Native.DeleteObject(dotBrush);

            IntPtr oldFont = Native.SelectObject(mem, _font);
            _ = Native.SetBkMode(mem, Native.TRANSPARENT);
            _ = Native.SetTextColor(mem, _state.Alert ? Native.Rgb(255, 210, 90) : Native.Rgb(238, 238, 238));

            string text = _state.Text ?? string.Empty;
            _ = Native.GetTextExtentPoint32W(mem, text, text.Length, out var size);
            _ = Native.TextOutW(mem, 28, (h - size.cy) / 2, text, text.Length);

            _ = Native.SelectObject(mem, oldFont);
            _ = Native.BitBlt(dc, 0, 0, w, h, mem, 0, 0, Native.SRCCOPY);

            _ = Native.SelectObject(mem, oldBmp);
            _ = Native.DeleteObject(bmp);
            _ = Native.DeleteDC(mem);
        }
        finally
        {
            Native.EndPaint(Handle, ref ps);
        }
    }

    public override void Dispose()
    {
        if (Handle != IntPtr.Zero) { try { Native.KillTimer(Handle, RepaintTimerId); } catch { } }
        base.Dispose();
        if (_font != IntPtr.Zero) Native.DeleteObject(_font);
        if (_background != IntPtr.Zero) Native.DeleteObject(_background);
    }
}

/// <summary>What the HUD shows. Alert flips the colour when frames are being lost.</summary>
internal readonly record struct HudState(string Text, bool Alert);
