using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// Logs when the focused window belongs to a program running as administrator while this app
/// is not. Windows does not deliver a normal program's hotkeys to an elevated one, so in that
/// game or app every hotkey silently does nothing - and the recorder never learns a key was
/// pressed, so without this the log cannot say why. It watches focus changes, not keys, which
/// is why it can see what the hotkeys cannot. Each program is reported once per run.
///
/// Must be started on the UI thread: an out-of-context WinEvent hook calls back through the
/// message loop of the thread that set it.
/// </summary>
internal sealed class ElevationWatch : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;

    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject,
                                       int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc,
                                                 uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(IntPtr token, int cls, out int value, int size, out int returned);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, char[] name, ref int size);

    // Held in a field: the hook calls through this delegate for as long as it is set, and a
    // collected delegate is a crash in native code, not an exception.
    private readonly WinEventProc _proc;
    private readonly IntPtr _hook;
    private readonly HashSet<string> _reported = new(StringComparer.OrdinalIgnoreCase);

    private ElevationWatch()
    {
        _proc = OnForeground;
        _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc,
                                0, 0, WINEVENT_OUTOFCONTEXT);
    }

    public static bool SelfElevated => IsElevated(GetCurrentProcess()) == true;

    /// <summary>Null when this app is itself elevated: then every hotkey arrives anyway.</summary>
    public static ElevationWatch? Start()
    {
        if (IsElevated(GetCurrentProcess()) == true) return null;
        var w = new ElevationWatch();
        if (w._hook == IntPtr.Zero) { Log.Write("elevation watch: could not set the focus hook"); return null; }
        return w;
    }

    private void OnForeground(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild,
                              uint thread, uint time)
    {
        try
        {
            if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0) return;
            var p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (p == IntPtr.Zero) return;
            try
            {
                // Unreadable is reported too, hedged: refusing a normal program's token query is
                // itself what an elevated or protected process tends to do.
                var elevated = IsElevated(p);
                if (elevated == false) return;
                var name = ImageName(p) ?? $"process {pid}";
                if (!_reported.Add(name)) return;
                Log.Write(elevated == true
                    ? $"focus: {name} runs as administrator, so no hotkey reaches the recorder while " +
                      "it has the focus. Use Restart as administrator in the tray menu to record it."
                    : $"focus: {name} would not say whether it runs as administrator. If the hotkeys " +
                      "do nothing while it has the focus, use Restart as administrator in the tray menu.");
            }
            finally { CloseHandle(p); }
        }
        catch { }   // diagnostics only; never let a callback from Windows throw
    }

    /// <summary>True or false when the token can be read, null when it cannot.</summary>
    private static bool? IsElevated(IntPtr process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return null;
        try
        {
            return GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _)
                ? elevated != 0 : null;
        }
        finally { CloseHandle(token); }
    }

    private static string? ImageName(IntPtr process)
    {
        var buf = new char[1024];
        int size = buf.Length;
        return QueryFullProcessImageNameW(process, 0, buf, ref size)
            ? Path.GetFileName(new string(buf, 0, size)) : null;
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
    }
}
