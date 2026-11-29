using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// Minimal replacement for the handful of things Windows Forms was doing: a window with a
/// managed WndProc, a message loop, a tray icon, a popup menu and an icon painter.
///
/// The instance is attached to the HWND through GWLP_USERDATA, handed over in the
/// CreateWindowEx parameter and picked up in WM_NCCREATE. That is the standard Win32 pattern
/// and it matters here for one specific reason: the very first messages a window receives
/// arrive DURING CreateWindowEx, before it has returned an HWND we could have stored, so any
/// scheme that maps HWND to instance afterwards silently drops them.
/// </summary>
internal abstract class NativeWindow : IDisposable
{
    // Must be a static field, not a local or a lambda passed inline: the class registration
    // stores a raw function pointer, so if the delegate is collected the next message is a
    // jump into freed memory.
    private static readonly Native.WndProcDelegate Thunk = StaticWndProc;
    private static readonly HashSet<string> RegisteredClasses = [];
    private static readonly Lock ClassGate = new();

    private GCHandle _self;

    public IntPtr Handle { get; private set; }
    public bool IsDisposed { get; private set; }

    protected abstract IntPtr OnMessage(uint msg, IntPtr wParam, IntPtr lParam, out bool handled);

    private static IntPtr StaticWndProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        NativeWindow? self = null;

        if (msg == Native.WM_NCCREATE)
        {
            // lpCreateParams is the first field of CREATESTRUCTW, so no struct marshalling.
            IntPtr param = Marshal.ReadIntPtr(l);
            if (param != IntPtr.Zero)
            {
                Native.SetWindowLongPtr(h, Native.GWLP_USERDATA, param);
                self = GCHandle.FromIntPtr(param).Target as NativeWindow;
                if (self != null) self.Handle = h;
            }
        }
        else
        {
            IntPtr ud = Native.GetWindowLongPtr(h, Native.GWLP_USERDATA);
            if (ud != IntPtr.Zero) self = GCHandle.FromIntPtr(ud).Target as NativeWindow;
        }

        if (self != null)
        {
            IntPtr result;
            bool handled;
            try { result = self.OnMessage(msg, w, l, out handled); }
            catch (Exception ex)
            {
                // A managed exception must never unwind through the Win32 dispatcher.
                Log.Write("window message handler threw: " + ex.Message);
                result = IntPtr.Zero;
                handled = false;
            }
            if (handled) return result;
        }

        return Native.DefWindowProcW(h, msg, w, l);
    }

    private static void EnsureClass(string name, IntPtr cursor, IntPtr background)
    {
        lock (ClassGate)
        {
            if (!RegisteredClasses.Add(name)) return;

            var wc = new Native.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
                style = Native.CS_HREDRAW | Native.CS_VREDRAW,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Thunk),
                hCursor = cursor,
                hbrBackground = background,
                lpszClassName = name,
            };
            if (Native.RegisterClassExW(ref wc) == 0)
            {
                RegisteredClasses.Remove(name);
                throw new InvalidOperationException(
                    $"RegisterClassEx failed for '{name}' (error {Marshal.GetLastWin32Error()})");
            }
        }
    }

    protected void CreateHandle(string className, uint exStyle, uint style,
                               int x, int y, int width, int height,
                               IntPtr cursor = default, IntPtr background = default)
    {
        EnsureClass(className, cursor, background);

        _self = GCHandle.Alloc(this);
        IntPtr hwnd = Native.CreateWindowExW(exStyle, className, null, style, x, y, width, height,
                                             IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                             GCHandle.ToIntPtr(_self));
        if (hwnd == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            _self.Free();
            throw new InvalidOperationException($"CreateWindowEx failed (error {err})");
        }
        Handle = hwnd;
    }

    public virtual void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;

        if (Handle != IntPtr.Zero)
        {
            try { Native.DestroyWindow(Handle); } catch { }
            Handle = IntPtr.Zero;
        }
        if (_self.IsAllocated) _self.Free();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Invisible window that owns the global hotkey registration, the one-second tick, the tray
/// callback and the marshalling of background completions back onto the UI thread - everything
/// ApplicationContext plus MessageForm used to cover between them.
/// </summary>
internal sealed class MessageWindow : NativeWindow
{
    private const uint WM_INVOKE = Native.WM_APP + 0x10;
    private static readonly IntPtr TickTimerId = 1;

    private readonly ConcurrentQueue<Action> _queue = new();

    /// <summary>WM_HOTKEY, carrying the hotkey id.</summary>
    public event Action<int>? HotkeyPressed;

    /// <summary>The one-second timer, once <see cref="StartTick"/> has been called.</summary>
    public event Action? Tick;

    /// <summary>Any other message; used for the tray icon callback.</summary>
    public event Action<uint, IntPtr, IntPtr>? Message;

    public MessageWindow()
    {
        // Off-screen rather than message-only (HWND_MESSAGE): a message-only window cannot be
        // the foreground window, and TrackPopupMenu needs a foreground owner or the menu hangs
        // around after you click away from it.
        CreateHandle("HeadlessRecorderMessageWindow", Native.WS_EX_TOOLWINDOW, Native.WS_POPUP,
                     -32000, -32000, 1, 1);
    }

    public void StartTick(uint intervalMs) => Native.SetTimer(Handle, TickTimerId, intervalMs, IntPtr.Zero);

    /// <summary>Queues work onto the UI thread. The old code called this BeginInvoke.</summary>
    public void Post(Action work)
    {
        if (IsDisposed || Handle == IntPtr.Zero) return;
        _queue.Enqueue(work);
        _ = Native.PostMessageW(Handle, WM_INVOKE, IntPtr.Zero, IntPtr.Zero);
    }

    protected override IntPtr OnMessage(uint msg, IntPtr w, IntPtr l, out bool handled)
    {
        handled = true;
        switch (msg)
        {
            case Win32.WM_HOTKEY:
                // The id is in the low word; mask rather than cast so this is a bit extraction
                // and not a narrowing conversion that could overflow.
                HotkeyPressed?.Invoke((int)(w.ToInt64() & 0xFFFF));
                return IntPtr.Zero;

            case WM_INVOKE:
                while (_queue.TryDequeue(out var work))
                {
                    try { work(); }
                    catch (Exception ex) { Log.Write("queued work threw: " + ex.Message); }
                }
                return IntPtr.Zero;

            case Native.WM_TIMER when w == TickTimerId:
                Tick?.Invoke();
                return IntPtr.Zero;

            default:
                Message?.Invoke(msg, w, l);
                handled = false;
                return IntPtr.Zero;
        }
    }

    public override void Dispose()
    {
        if (Handle != IntPtr.Zero) { try { Native.KillTimer(Handle, TickTimerId); } catch { } }
        base.Dispose();
    }
}

/// <summary>The message loop. <see cref="Quit"/> is what ApplicationContext.ExitThread was.</summary>
internal static class UiLoop
{
    public static void Run()
    {
        while (Native.GetMessageW(out var m, IntPtr.Zero, 0, 0) > 0)
        {
            Native.TranslateMessage(ref m);
            Native.DispatchMessageW(ref m);
        }
    }

    /// <summary>
    /// Nested loop for a modal window, replacing Form.ShowDialog. Runs until the predicate says
    /// the window is gone. A WM_QUIT seen here is re-posted: it belongs to the outer loop, and
    /// swallowing it would leave the app running with nothing left to quit it.
    /// </summary>
    public static void RunModal(Func<bool> stillOpen)
    {
        while (stillOpen())
        {
            int r = Native.GetMessageW(out var m, IntPtr.Zero, 0, 0);
            if (r <= 0) { Native.PostQuitMessage(0); return; }
            Native.TranslateMessage(ref m);
            Native.DispatchMessageW(ref m);
        }
    }

    /// <summary>Drains pending messages without blocking - the old Application.DoEvents.</summary>
    public static void DoEvents()
    {
        while (Native.PeekMessageW(out var m, IntPtr.Zero, 0, 0, Native.PM_REMOVE))
        {
            if (m.message == Native.WM_QUIT) { Native.PostQuitMessage(0); return; }
            Native.TranslateMessage(ref m);
            Native.DispatchMessageW(ref m);
        }
    }

    public static void Quit() => Native.PostQuitMessage(0);
}

/// <summary>Shell_NotifyIcon wrapper: what NotifyIcon was.</summary>
internal sealed class TrayIcon : IDisposable
{
    public const uint CallbackMessage = Native.WM_APP + 0x20;

    private Native.NOTIFYICONDATAW _data;
    private bool _added;

    public TrayIcon(IntPtr owner, IntPtr icon, string tip)
    {
        _data = new Native.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<Native.NOTIFYICONDATAW>(),
            hWnd = owner,
            uID = 1,
            uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP,
            uCallbackMessage = CallbackMessage,
            hIcon = icon,
            szTip = Truncate(tip, 127),
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
        _added = Native.Shell_NotifyIconW(Native.NIM_ADD, ref _data);
        if (!_added) Log.Write("tray: Shell_NotifyIcon(NIM_ADD) failed");
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    public void SetIcon(IntPtr icon)
    {
        _data.hIcon = icon;
        _data.uFlags = Native.NIF_ICON;
        _ = Native.Shell_NotifyIconW(Native.NIM_MODIFY, ref _data);
    }

    public void SetTip(string tip)
    {
        _data.szTip = Truncate(tip, 127);
        _data.uFlags = Native.NIF_TIP;
        _ = Native.Shell_NotifyIconW(Native.NIM_MODIFY, ref _data);
    }

    /// <summary>
    /// quiet: an information icon and no sound, for setup news. Otherwise a warning with the
    /// system alert sound, kept for things that actually went wrong with a recording.
    /// </summary>
    public void Balloon(string title, string text, bool quiet = false)
    {
        _data.szInfoTitle = Truncate(title, 63);
        _data.szInfo = Truncate(text, 255);
        _data.dwInfoFlags = quiet ? Native.NIIF_INFO | Native.NIIF_NOSOUND : Native.NIIF_WARNING;
        _data.uVersionOrTimeout = 6000;
        _data.uFlags = Native.NIF_INFO;
        _ = Native.Shell_NotifyIconW(Native.NIM_MODIFY, ref _data);
        _data.szInfo = string.Empty;
    }

    public void Dispose()
    {
        if (!_added) return;
        _added = false;
        try { Native.Shell_NotifyIconW(Native.NIM_DELETE, ref _data); } catch { }
    }
}

/// <summary>
/// Popup menu builder: what ContextMenuStrip was. Command ids are indices into one action list
/// shared by the whole tree, because TrackPopupMenuEx returns a single id however deep the item
/// was nested.
/// </summary>
internal sealed class MenuBuilder : IDisposable
{
    private readonly IntPtr _menu;
    private readonly List<Action?> _actions;
    private readonly bool _root;

    public MenuBuilder() : this([], root: true) { }

    private MenuBuilder(List<Action?> actions, bool root)
    {
        _actions = actions;
        _root = root;
        _menu = Native.CreatePopupMenu();
    }

    /// <summary>
    /// A tab in <paramref name="text"/> right-aligns what follows it, which is how a menu shows
    /// a shortcut. A radio item draws a dot instead of a tick, for one-of-several choices.
    /// </summary>
    public void Item(string text, Action onClick, bool enabled = true, bool isChecked = false,
                     bool radio = false)
    {
        _actions.Add(onClick);
        int id = _actions.Count;
        uint flags = Native.MF_STRING;
        if (!enabled) flags |= Native.MF_GRAYED;
        if (isChecked && !radio) flags |= Native.MF_CHECKED;
        _ = Native.AppendMenuW(_menu, flags, id, text);
        if (isChecked && radio)
            _ = Native.CheckMenuRadioItem(_menu, (uint)id, (uint)id, (uint)id, Native.MF_BYCOMMAND);
    }

    /// <summary>A grey line that says something and does nothing when clicked.</summary>
    public void Info(string text) =>
        Native.AppendMenuW(_menu, Native.MF_STRING | Native.MF_GRAYED, IntPtr.Zero, text);

    /// <summary>
    /// Menus treat '&amp;' as the mnemonic marker, so "Tom &amp; Jerry" would show as "Tom _Jerry".
    /// Anything not written here - a path, a profile name - goes through this first.
    /// </summary>
    public static string Literal(string s) => s.Replace("&", "&&", StringComparison.Ordinal);

    public void Separator() => Native.AppendMenuW(_menu, Native.MF_SEPARATOR, IntPtr.Zero, null);

    /// <summary>The child is owned by this menu; DestroyMenu on the root frees the whole tree.</summary>
    public MenuBuilder Submenu(string text, bool enabled = true)
    {
        var child = new MenuBuilder(_actions, root: false);
        uint flags = Native.MF_POPUP | Native.MF_STRING;
        if (!enabled) flags |= Native.MF_GRAYED;
        _ = Native.AppendMenuW(_menu, flags, child._menu, text);
        return child;
    }

    /// <summary>
    /// True while a tray menu is up. TrackPopupMenuEx runs its own message loop and still
    /// dispatches the hotkeys, so a hotkey handler can find itself running inside it.
    /// </summary>
    public static bool IsOpen { get; private set; }

    private static Action? _afterClose;

    /// <summary>
    /// Closes the open menu and runs <paramref name="work"/> once TrackPopupMenuEx has
    /// returned. Running a modal selector from inside the menu's loop instead leaves the menu
    /// holding the mouse capture underneath it.
    /// </summary>
    public static void CloseThen(Action work)
    {
        _afterClose = work;
        _ = Native.EndMenu();
    }

    /// <summary>
    /// SetForegroundWindow before and a WM_NULL after are both required. Without them the menu
    /// stays on screen after you click elsewhere - the documented Win32 quirk, not a guess.
    /// </summary>
    public void Show(IntPtr owner)
    {
        _ = Native.SetForegroundWindow(owner);
        Win32.GetCursorPos(out var p);

        int cmd;
        IsOpen = true;
        try
        {
            cmd = Native.TrackPopupMenuEx(
                _menu, Native.TPM_RIGHTBUTTON | Native.TPM_RETURNCMD | Native.TPM_NONOTIFY,
                p.X, p.Y, owner, IntPtr.Zero);
        }
        finally { IsOpen = false; }

        _ = Native.PostMessageW(owner, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);

        var after = _afterClose;
        _afterClose = null;
        if (after != null)
        {
            try { after(); }
            catch (Exception ex) { Log.Write("work deferred past the menu threw: " + ex.Message); }
            return;
        }

        if (cmd > 0 && cmd <= _actions.Count)
        {
            try { _actions[cmd - 1]?.Invoke(); }
            catch (Exception ex) { Log.Write("menu action threw: " + ex.Message); }
        }
    }

    public void Dispose()
    {
        if (_root && _menu != IntPtr.Zero) Native.DestroyMenu(_menu);
    }
}

/// <summary>
/// Draws the two tray icons pixel by pixel. GDI+ was the only thing left needing
/// System.Drawing.Common, and a 32x32 circle is arithmetic - 4x4 supersampling gives cleaner
/// edges than GDI's aliased Ellipse would have anyway.
/// </summary>
internal static class Icons
{
    public static IntPtr MakeCircle(int r, int g, int b, bool solid)
    {
        const int n = 32;
        const double cx = 15.5, cy = 15.5, outer = 12.25, inner = 8.75;

        var pixels = new uint[n * n];
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                int hits = 0;
                for (int sy = 0; sy < 4; sy++)
                {
                    for (int sx = 0; sx < 4; sx++)
                    {
                        double px = x + (sx + 0.5) / 4.0 - cx;
                        double py = y + (sy + 0.5) / 4.0 - cy;
                        double d = Math.Sqrt(px * px + py * py);
                        if (d <= outer && (solid || d >= inner)) hits++;
                    }
                }
                if (hits == 0) continue;

                uint a = (uint)(255 * hits / 16);
                // A DIB is BGRA in memory order, which is 0xAARRGGBB read as a uint.
                pixels[y * n + x] = (a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
            }
        }

        var header = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = n,
            biHeight = -n,          // negative: top-down, so row 0 is the top row
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Native.BI_RGB,
        };

        IntPtr screen = Native.GetDC(IntPtr.Zero);
        IntPtr colour = Native.CreateDIBSection(screen, ref header, Native.DIB_RGB_COLORS,
                                                out IntPtr bits, IntPtr.Zero, 0);
        _ = Native.ReleaseDC(IntPtr.Zero, screen);
        if (colour == IntPtr.Zero) return IntPtr.Zero;

        Marshal.Copy(Array.ConvertAll(pixels, v => unchecked((int)v)), 0, bits, pixels.Length);

        // An all-zero mask means "take the colour bitmap as-is"; the alpha channel does the
        // shaping. Supplying no mask at all is not allowed, hence the empty 1bpp bitmap.
        IntPtr mask = Native.CreateBitmap(n, n, 1, 1, IntPtr.Zero);

        var info = new Native.ICONINFO { fIcon = true, hbmMask = mask, hbmColor = colour };
        IntPtr icon = Native.CreateIconIndirect(ref info);

        _ = Native.DeleteObject(colour);
        _ = Native.DeleteObject(mask);
        return icon;
    }
}
