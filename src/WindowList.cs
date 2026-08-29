using System.Runtime.InteropServices;

namespace Recorder;

internal sealed record WindowInfo(IntPtr Handle, Rectangle Bounds, string Title);

/// <summary>
/// Snapshot of candidate top-level windows, topmost first. Taken BEFORE the selector overlay
/// is shown, because once the overlay is up WindowFromPoint would only ever return the
/// overlay itself. ShareX does hover highlighting the same way.
/// </summary>
internal static class WindowList
{
    public static List<WindowInfo> Snapshot(HashSet<IntPtr>? exclude = null)
    {
        var result = new List<WindowInfo>();
        var shell = Win32.GetShellWindow();
        var desktop = Win32.GetDesktopWindow();
        uint self = (uint)Environment.ProcessId;
        var virt = SystemInformation.VirtualScreen;

        // EnumWindows walks top-level windows in Z-order, topmost first.
        Win32.EnumWindows((h, _) =>
        {
            if (h == shell || h == desktop) return true;
            if (exclude != null && exclude.Contains(h)) return true;
            if (!Win32.IsWindowVisible(h) || Win32.IsIconic(h)) return true;

            // A zero thread id means the window died between EnumWindows handing it to us and
            // this call, in which case pid is meaningless and the window is not a candidate.
            if (Win32.GetWindowThreadProcessId(h, out uint pid) == 0) return true;
            if (pid == self) return true;

            long ex = Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return true;

            long st = Win32.GetWindowLongPtr(h, Win32.GWL_STYLE).ToInt64();
            if ((st & Win32.WS_CHILD) != 0) return true;

            // Cloaked windows are the invisible UWP shells that would otherwise sit on top of
            // everything and swallow every hover.
            if (Win32.DwmGetWindowAttribute(h, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                && cloaked != 0)
                return true;

            var bounds = GetVisibleBounds(h);
            if (bounds.Width < 32 || bounds.Height < 32) return true;

            bounds = Rectangle.Intersect(bounds, virt);
            if (bounds.Width < 32 || bounds.Height < 32) return true;

            result.Add(new WindowInfo(h, bounds, Win32.GetWindowTitle(h)));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    public static Rectangle GetVisibleBounds(IntPtr hWnd)
    {
        if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS,
                                        out Win32.RECT ext, Marshal.SizeOf<Win32.RECT>()) == 0)
        {
            var r = ext.ToRectangle();
            if (r.Width > 0 && r.Height > 0) return r;
        }
        return Win32.GetWindowRect(hWnd, out var fallback) ? fallback.ToRectangle() : Rectangle.Empty;
    }

    /// <summary>Topmost window in the snapshot containing a virtual-desktop point.</summary>
    public static WindowInfo? HitTest(List<WindowInfo> windows, Point virtualPoint)
        => windows.FirstOrDefault(w => w.Bounds.Contains(virtualPoint));
}
