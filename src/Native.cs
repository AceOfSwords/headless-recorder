using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// The Win32 surface that replaced Windows Forms.
///
/// WHY THIS FILE EXISTS. WinForms cost about 24 MB of payload for a tray icon, a context menu,
/// two painted windows and a message loop - but the size was the smaller half of the problem.
/// The SDK refuses to trim an app that references it (NETSDK1175), and trimming is what took the
/// payload from 209.8 MB to 21.1 MB. Dropping WinForms was therefore not a micro optimisation;
/// it was the precondition for every other size lever.
///
/// Everything here is the plain Win32 equivalent of something WinForms was doing for us.
/// </summary>
internal static class Native
{
    // ---- window classes and creation ----

    public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public Win32.POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public Win32.RECT rcPaint;
        public int fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE { public int cx, cy; }

    public const uint CS_HREDRAW = 0x0002, CS_VREDRAW = 0x0001;
    public const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
    public const uint WS_EX_LAYERED = 0x00080000, WS_EX_TRANSPARENT = 0x00000020,
                      WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080,
                      WS_EX_TOPMOST = 0x00000008;

    public const int GWLP_USERDATA = -21;
    public const int SW_HIDE = 0, SW_SHOW = 5, SW_SHOWNA = 8;

    public const uint WM_DESTROY = 0x0002, WM_CLOSE = 0x0010, WM_PAINT = 0x000F,
                      WM_ERASEBKGND = 0x0014, WM_TIMER = 0x0113, WM_NCCREATE = 0x0081,
                      WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202,
                      WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_KEYDOWN = 0x0100,
                      WM_SETCURSOR = 0x0020, WM_QUIT = 0x0012, WM_NULL = 0x0000,
                      WM_APP = 0x8000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW c);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowExW(uint exStyle, string className, string? windowName,
        uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DefWindowProcW(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyWindow(IntPtr h);

    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool UpdateWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out Win32.RECT r);
    [DllImport("user32.dll")] public static extern bool InvalidateRect(IntPtr h, IntPtr r, bool erase);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadCursorW(IntPtr inst, IntPtr name);

    [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr cursor);

    public static readonly IntPtr IDC_ARROW = 32512, IDC_CROSS = 32515;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr h, int index, IntPtr v);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr h, int index);

    [DllImport("user32.dll")]
    public static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    public const uint LWA_ALPHA = 0x2;

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;

    // ---- message loop ----

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetMessageW(out MSG m, IntPtr h, uint min, uint max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PeekMessageW(out MSG m, IntPtr h, uint min, uint max, uint remove);
    public const uint PM_REMOVE = 0x1;

    [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG m);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DispatchMessageW(ref MSG m);

    [DllImport("user32.dll")] public static extern void PostQuitMessage(int code);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")] public static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr cb);
    [DllImport("user32.dll")] public static extern bool KillTimer(IntPtr h, IntPtr id);

    // ---- painting ----

    [DllImport("user32.dll")] public static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] public static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] public static extern int FillRect(IntPtr dc, ref Win32.RECT r, IntPtr brush);

    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    public const uint SRCCOPY = 0x00CC0020;

    /// <summary>
    /// Makes a screen BitBlt include layered windows. Menus, their drop shadows and anything
    /// mid-fade are layered, and without this flag they can be missing from the copy.
    /// </summary>
    public const uint CAPTUREBLT = 0x40000000;

    [DllImport("gdi32.dll")] public static extern IntPtr CreateSolidBrush(uint colorref);
    [DllImport("gdi32.dll")] public static extern IntPtr CreatePen(int style, int width, uint colorref);
    public const int PS_SOLID = 0, PS_DASH = 1;

    [DllImport("gdi32.dll", EntryPoint = "Rectangle")]
    public static extern bool GdiRectangle(IntPtr dc, int l, int t, int r, int b);

    [DllImport("gdi32.dll")] public static extern IntPtr GetStockObject(int i);
    public const int NULL_BRUSH = 5;

    [DllImport("gdi32.dll")] public static extern uint SetTextColor(IntPtr dc, uint colorref);
    [DllImport("gdi32.dll")] public static extern int SetBkMode(IntPtr dc, int mode);
    public const int TRANSPARENT = 1;

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    public static extern bool TextOutW(IntPtr dc, int x, int y, string s, int len);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetTextExtentPoint32W(IntPtr dc, string s, int len, out SIZE sz);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFontW(int h, int w, int esc, int orient, int weight,
        uint italic, uint underline, uint strikeout, uint charSet, uint outPrec, uint clipPrec,
        uint quality, uint pitchAndFamily, string face);
    public const int FW_NORMAL = 400, FW_BOLD = 700;
    public const uint DEFAULT_CHARSET = 1, CLEARTYPE_QUALITY = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct BLENDFUNCTION { public byte Op, Flags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("msimg32.dll")]
    public static extern bool AlphaBlend(IntPtr dst, int x, int y, int w, int h,
                                         IntPtr src, int sx, int sy, int sw, int sh, BLENDFUNCTION bf);

    /// <summary>COLORREF is 0x00BBGGRR - byte order reversed from the usual RGB literal.</summary>
    public static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));

    // ---- DIB sections, for icons and the frozen screenshot ----

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage,
                                                 out IntPtr bits, IntPtr section, uint offset);
    public const uint DIB_RGB_COLORS = 0, BI_RGB = 0;

    /// <summary>GDI batches drawing; flush before reading a DIB section's bits directly.</summary>
    [DllImport("gdi32.dll")] public static extern bool GdiFlush();

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot, yHotspot;
        public IntPtr hbmMask, hbmColor;
    }

    [DllImport("user32.dll")] public static extern IntPtr CreateIconIndirect(ref ICONINFO ii);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, IntPtr bits);

    // ---- work area ----

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfoW(uint action, uint param, ref Win32.RECT rect, uint winIni);

    public const uint SPI_GETWORKAREA = 0x30;

    // ---- message box ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MSGBOXPARAMSW
    {
        public uint cbSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string lpszText;
        public string lpszCaption;
        public uint dwStyle;
        public IntPtr lpszIcon;
        public IntPtr dwContextHelpId;
        public IntPtr lpfnMsgBoxCallback;
        public uint dwLanguageId;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int MessageBoxIndirectW(ref MSGBOXPARAMSW p);

    public const uint MB_YESNO = 0x4, MB_USERICON = 0x80, MB_SETFOREGROUND = 0x10000,
                      MB_TOPMOST = 0x40000;
    public static readonly IntPtr IDI_QUESTION = 32514;
    public const int IDYES = 6;

    /// <summary>
    /// A Yes/No question that makes no sound. MessageBox plays the system sound belonging to
    /// its icon; MB_USERICON plays none, so the stock question-mark icon is supplied that way
    /// instead. A setup question from a quiet tray app should not arrive with a system alert.
    /// </summary>
    public static bool AskQuietly(IntPtr owner, string text, string caption)
    {
        var p = new MSGBOXPARAMSW
        {
            cbSize = (uint)Marshal.SizeOf<MSGBOXPARAMSW>(),
            hwndOwner = owner,
            lpszText = text,
            lpszCaption = caption,
            dwStyle = MB_YESNO | MB_USERICON | MB_SETFOREGROUND | MB_TOPMOST,
            lpszIcon = IDI_QUESTION,
        };
        return MessageBoxIndirectW(ref p) == IDYES;
    }

    // ---- menus ----

    [DllImport("user32.dll")] public static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] public static extern bool DestroyMenu(IntPtr m);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool AppendMenuW(IntPtr m, uint flags, IntPtr idOrSubmenu, string? item);

    [DllImport("user32.dll")]
    public static extern int TrackPopupMenuEx(IntPtr m, uint flags, int x, int y, IntPtr h, IntPtr p);

    [DllImport("user32.dll")] public static extern bool EndMenu();

    public const uint MF_STRING = 0x0, MF_SEPARATOR = 0x800, MF_POPUP = 0x10,
                      MF_CHECKED = 0x8, MF_GRAYED = 0x1, MF_BYCOMMAND = 0x0;

    /// <summary>AppendMenu cannot make a radio item; this is the documented way to get the dot.</summary>
    [DllImport("user32.dll")]
    public static extern bool CheckMenuRadioItem(IntPtr m, uint first, uint last, uint check, uint flags);
    public const uint TPM_RIGHTBUTTON = 0x2, TPM_RETURNCMD = 0x100, TPM_NONOTIFY = 0x80;

    // ---- tray icon ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID, uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATAW d);

    public const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    public const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10;
    public const uint NIIF_INFO = 0x1, NIIF_WARNING = 0x2, NIIF_NOSOUND = 0x10;

    // ---- displays ----

    public delegate bool MonitorEnumProc(IntPtr mon, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc cb, IntPtr data);

    public const int SM_CXSCREEN = 0, SM_CYSCREEN = 1,
                     SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77,
                     SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    public static Rectangle VirtualScreen => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN));

    public static Rectangle PrimaryScreen => new(
        0, 0, GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));

    /// <summary>
    /// All monitor rectangles, primary first. The DXGI order is what ddagrab needs; this is
    /// only the fallback for when DXGI is unavailable.
    /// </summary>
    public static List<(Rectangle Bounds, string Device)> AllMonitors()
    {
        var found = new List<(Rectangle, string)>();
        MonitorEnumProc cb = (mon, _, _, _) =>
        {
            var mi = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfoW(mon, ref mi))
            {
                bool primary = (mi.dwFlags & 1) != 0;
                var entry = (mi.rcMonitor.ToRectangle(), mi.szDevice ?? string.Empty);
                if (primary) found.Insert(0, entry); else found.Add(entry);
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return found;
    }
}
