using System.Runtime.InteropServices;

namespace Recorder;

internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);

        public static RECT From(Rectangle r) =>
            new() { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
        public POINT(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    // ---- hotkeys ----
    public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    public const int WM_HOTKEY = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // ---- windows ----
    public const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    public const long WS_EX_TOOLWINDOW = 0x00000080;

    // WDA_EXCLUDEFROMCAPTURE tells DWM to leave this window out of every capture path - WGC,
    // Desktop Duplication and PrintWindow alike - while it stays visible on the physical
    // screen. It is what lets the HUD sit over a game without appearing in the recording.
    // Windows 10 2004 (19041) or newer; older builds only have WDA_MONITOR, which blanks the
    // window to black on screen too, so there we simply do not show a HUD.
    public const uint WDA_NONE = 0x00;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    public const long WS_CHILD = 0x40000000;

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] public static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    // A span rather than a StringBuilder: StringBuilder marshalling allocates and copies twice,
    // and this runs for every top-level window each time the selector opens.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextW(IntPtr hWnd, ref char text, int maxCount);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextLengthW(IntPtr hWnd);

    public static string GetWindowTitle(IntPtr hWnd)
    {
        int len = GetWindowTextLengthW(hWnd);
        if (len <= 0) return string.Empty;

        // GetWindowTextLengthW can over-report, and the title may also change between the two
        // calls, so the copied length is whatever the second call actually reports.
        char[]? rented = len + 1 > 256 ? System.Buffers.ArrayPool<char>.Shared.Rent(len + 1) : null;
        try
        {
            Span<char> buffer = rented ?? stackalloc char[256];
            int copied = GetWindowTextW(hWnd, ref MemoryMarshal.GetReference(buffer), buffer.Length);
            return copied <= 0 ? string.Empty : new string(buffer[..copied]);
        }
        finally
        {
            if (rented != null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, ref char name, int maxCount);

    /// <summary>Window class names are at most 256 characters, so a stack buffer always fits.</summary>
    public static string GetClassName(IntPtr hWnd)
    {
        Span<char> buffer = stackalloc char[257];
        int copied = GetClassNameW(hWnd, ref MemoryMarshal.GetReference(buffer), buffer.Length);
        return copied <= 0 ? string.Empty : new string(buffer[..copied]);
    }

    // ---- DWM ----
    // GetWindowRect includes the invisible resize border (roughly 7px per side on Win10/11),
    // so it would record a transparent margin around every window.
    // DWMWA_EXTENDED_FRAME_BOUNDS gives the rect the user actually sees.
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const int DWMWA_CLOAKED = 14;

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out RECT val, int size);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int val, int size);

    // ---- monitors ----
    public const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromRect(ref RECT r, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX mi);

    // ---- misc ----
    [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] public static extern bool AllocConsole();
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);

    public const int ATTACH_PARENT_PROCESS = -1;
}
