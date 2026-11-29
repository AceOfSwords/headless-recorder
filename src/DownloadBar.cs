namespace Recorder;

/// <summary>
/// A small progress strip in the bottom-right corner of the primary display, above the
/// taskbar and so next to the tray icon it belongs to. Shown only while something downloads.
///
/// Same construction as the HUD - layered, click-through, never activated - because it has the
/// same job: say something without getting in the way of whatever you were doing.
/// </summary>
internal sealed class DownloadBar : NativeWindow
{
    private const int Width = 300, Height = 44;
    private static readonly IntPtr RepaintTimerId = 8;

    private readonly Func<int> _percent;
    private readonly string _label;
    private readonly IntPtr _font;
    private readonly IntPtr _background, _track, _fill;

    private DownloadBar(string label, Func<int> percent)
    {
        _label = label;
        _percent = percent;

        CreateHandle("HeadlessRecorderDownloadBar",
                     Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE |
                     Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST,
                     Native.WS_POPUP, 0, 0, Width, Height);
        _ = Native.SetLayeredWindowAttributes(Handle, 0, 230, Native.LWA_ALPHA);

        _font = Native.CreateFontW(-13, 0, 0, 0, Native.FW_BOLD, 0, 0, 0,
                                   Native.DEFAULT_CHARSET, 0, 0, Native.CLEARTYPE_QUALITY, 0,
                                   "Segoe UI");
        _background = Native.CreateSolidBrush(Native.Rgb(24, 24, 24));
        _track = Native.CreateSolidBrush(Native.Rgb(70, 70, 70));
        _fill = Native.CreateSolidBrush(Native.Rgb(80, 160, 255));
    }

    /// <summary>Never throws: without the bar the tray tooltip still shows progress.</summary>
    public static DownloadBar? TryShow(string label, Func<int> percent)
    {
        DownloadBar? bar = null;
        try
        {
            bar = new DownloadBar(label, percent);

            var area = new Win32.RECT();
            if (!Native.SystemParametersInfoW(Native.SPI_GETWORKAREA, 0, ref area, 0))
            {
                var s = Native.PrimaryScreen;
                area = new Win32.RECT { Left = 0, Top = 0, Right = s.Width, Bottom = s.Height - 48 };
            }

            const int pad = 12;
            _ = Native.SetWindowPos(bar.Handle, Native.HWND_TOPMOST,
                                    area.Right - Width - pad, area.Bottom - Height - pad,
                                    Width, Height, Native.SWP_NOACTIVATE);
            _ = Native.ShowWindow(bar.Handle, Native.SW_SHOWNA);
            _ = Native.SetTimer(bar.Handle, RepaintTimerId, 200, IntPtr.Zero);
            return bar;
        }
        catch (Exception ex)
        {
            Log.Write("download bar: could not show: " + ex.Message);
            try { bar?.Dispose(); } catch { }
            return null;
        }
    }

    protected override IntPtr OnMessage(uint msg, IntPtr w, IntPtr l, out bool handled)
    {
        switch (msg)
        {
            case Native.WM_TIMER when w == RepaintTimerId:
                _ = Native.InvalidateRect(Handle, IntPtr.Zero, false);
                handled = true;
                return IntPtr.Zero;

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
            int pct = Math.Clamp(_percent(), 0, 100);

            // Off-screen and blitted once, as in the HUD, so the 5 Hz repaint never flickers.
            IntPtr mem = Native.CreateCompatibleDC(dc);
            IntPtr bmp = Native.CreateCompatibleBitmap(dc, Width, Height);
            IntPtr oldBmp = Native.SelectObject(mem, bmp);

            var full = new Win32.RECT { Left = 0, Top = 0, Right = Width, Bottom = Height };
            _ = Native.FillRect(mem, ref full, _background);

            IntPtr oldFont = Native.SelectObject(mem, _font);
            _ = Native.SetBkMode(mem, Native.TRANSPARENT);
            _ = Native.SetTextColor(mem, Native.Rgb(238, 238, 238));
            string text = $"{_label}   {pct}%";
            _ = Native.TextOutW(mem, 12, 7, text, text.Length);
            _ = Native.SelectObject(mem, oldFont);

            var track = new Win32.RECT { Left = 12, Top = 28, Right = Width - 12, Bottom = 34 };
            _ = Native.FillRect(mem, ref track, _track);
            var fill = track with { Right = track.Left + (track.Right - track.Left) * pct / 100 };
            if (fill.Right > fill.Left) _ = Native.FillRect(mem, ref fill, _fill);

            _ = Native.BitBlt(dc, 0, 0, Width, Height, mem, 0, 0, Native.SRCCOPY);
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
        foreach (var h in new[] { _font, _background, _track, _fill })
            if (h != IntPtr.Zero) Native.DeleteObject(h);
    }
}
