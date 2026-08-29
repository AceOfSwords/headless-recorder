namespace Recorder;

/// <summary>
/// Beep() blocks for its full duration, so every cue is fired off the calling thread to keep
/// the hotkey response instant.
/// </summary>
internal static class Sounds
{
    public static void Start() => Task.Run(() => Win32.Beep(1000, 70));
    public static void Stop() => Task.Run(() => Win32.Beep(700, 70));
    public static void ConfigOk() => Task.Run(() => Win32.Beep(1500, 35));

    public static void Error() => Task.Run(() =>
    {
        Win32.Beep(320, 150);
        Win32.Beep(240, 220);
    });
}

internal static class Log
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "recorder");

    public static string FilePath => Path.Combine(Dir, "recorder.log");

    private static readonly object Gate = new();

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var path = FilePath;

                // Keep the log from growing without bound.
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
                {
                    var keep = File.ReadAllLines(path);
                    File.WriteAllLines(path, keep.Skip(Math.Max(0, keep.Length - 2000)));
                }

                File.AppendAllText(path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
            catch
            {
                // Logging must never take the app down.
            }
        }
    }
}

internal static class Hotkey
{
    public static bool TryParse(string combo, out uint mods, out uint vk, out string? error)
    {
        // MOD_NOREPEAT stops auto-repeat firing a burst of toggles if the key is held.
        mods = Win32.MOD_NOREPEAT;
        vk = 0;
        error = null;

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) { error = "empty hotkey"; return false; }

        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control": mods |= Win32.MOD_CONTROL; break;
                case "shift": mods |= Win32.MOD_SHIFT; break;
                case "alt": mods |= Win32.MOD_ALT; break;
                case "win":
                case "super": mods |= Win32.MOD_WIN; break;
                default: error = $"unknown modifier '{parts[i]}'"; return false;
            }
        }

        var keyName = parts[^1];
        if (!TryParseKey(keyName, out var key))
        {
            error = $"unknown key '{keyName}'";
            return false;
        }

        // Mouse buttons are perfectly valid Keys values but can never arrive as a WM_HOTKEY,
        // so registration would succeed and the hotkey would simply never fire.
        if (key >= Keys.LButton && key <= Keys.XButton2)
        {
            error = $"'{keyName}' resolves to a mouse button, not a key";
            return false;
        }

        vk = (uint)key;
        return true;
    }

    private static bool TryParseKey(string name, out Keys key)
    {
        key = Keys.None;

        // A bare digit must mean the digit key. Enum.TryParse would instead read it as the
        // numeric enum VALUE, so "4" silently became Keys.MButton (4) rather than Keys.D4 (52).
        if (name.Length == 1 && name[0] >= '0' && name[0] <= '9')
        {
            key = Keys.D0 + (name[0] - '0');
            return true;
        }

        // Same trap for any all-digit string; reject rather than guess.
        if (name.All(char.IsDigit)) return false;

        var canonical = name.ToLowerInvariant() switch
        {
            "esc" => "Escape",
            "del" => "Delete",
            "ins" => "Insert",
            "pgup" => "PageUp",
            "pgdn" or "pgdown" => "PageDown",
            "prtsc" or "prtscr" or "printscr" => "PrintScreen",
            "break" => "Pause",
            _ => name,
        };

        return Enum.TryParse(canonical, true, out key) && key != Keys.None;
    }
}

/// <summary>
/// Invisible window that owns the global hotkey registration and doubles as the UI-thread
/// marshalling target for background completions.
/// </summary>
internal sealed class MessageForm : Form
{
    public event Action<int>? HotkeyPressed;

    public MessageForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        ClientSize = new Size(1, 1);
        _ = Handle;   // force handle creation; RegisterHotKey needs an HWND
    }

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32.WM_HOTKEY) HotkeyPressed?.Invoke((int)m.WParam);
        base.WndProc(ref m);
    }
}

/// <summary>
/// "Start with Windows" via the per-user Run key. Deliberately not Task Scheduler: the registry
/// needs no elevation to set. The cost is that a process started this way is never elevated, so
/// the global hotkey cannot fire while an elevated window has focus - Task Scheduler with
/// "run with highest privileges" is still the answer for that, and the README says so.
/// </summary>
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "recorder";

    private static string CommandLine =>
        "\"" + Environment.ProcessPath?.Replace("\"", string.Empty) + "\"";

    public static bool IsEnabled()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            var v = k?.GetValue(ValueName) as string;
            return !string.IsNullOrEmpty(v);
        }
        catch { return false; }
    }

    public static bool TrySet(bool enabled, out string? error)
    {
        error = null;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (k == null) { error = "could not open the Run key"; return false; }

            if (enabled)
            {
                if (string.IsNullOrEmpty(Environment.ProcessPath))
                {
                    error = "the executable path is unknown";
                    return false;
                }
                k.SetValue(ValueName, CommandLine);
            }
            else
            {
                k.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message.Split('\n')[0];
            return false;
        }
    }
}
