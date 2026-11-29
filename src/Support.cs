using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// The app's only feedback while it is headless, so they have to be easy to live with.
///
/// They used to be kernel32 Beep(): a raw square wave, harsh at any pitch. These are soft
/// wooden knocks - a sine with one inharmonic overtone, like a marimba bar, a 4 ms attack and
/// a fast exponential decay - synthesised once at startup and played as ordinary sounds, so
/// they follow the system volume and output device. Higher means start, lower means stop;
/// two falling knocks mean something went wrong.
/// </summary>
internal static class Sounds
{
    private static readonly Tone StartTone = Tone.Wood(0.25, (880, 0));
    private static readonly Tone StopTone = Tone.Wood(0.25, (587, 0));
    private static readonly Tone OkTone = Tone.Wood(0.15, (1175, 0));
    private static readonly Tone ErrorTone = Tone.Wood(0.22, (440, 0), (330, 0.13));

    /// <summary>
    /// How long the start knock lasts, with margin for the audio stack to get it out. Capture
    /// begins only after this, so the knock is not in the recording.
    /// </summary>
    public const int StartDurationMs = 300;

    public static void Start() => StartTone.Play();
    public static void Stop() => StopTone.Play();
    public static void ConfigOk() => OkTone.Play();
    public static void Error() => ErrorTone.Play();
}

/// <summary>A short synthesised sound held in memory as a WAV.</summary>
internal sealed class Tone
{
    private const int Rate = 48000;
    private const uint SND_ASYNC = 0x1, SND_NODEFAULT = 0x2, SND_MEMORY = 0x4;

    [DllImport("winmm.dll")]
    private static extern bool PlaySoundW(IntPtr sound, IntPtr module, uint flags);

    // Pinned for the life of the process: PlaySound with SND_ASYNC reads the buffer while it
    // plays, after the call has returned, so the GC must never move it.
    private readonly IntPtr _wav;

    private Tone(byte[] wav) => _wav = GCHandle.Alloc(wav, GCHandleType.Pinned).AddrOfPinnedObject();

    /// <summary>Never blocks, never throws: a missing sound must not cost a recording.</summary>
    public void Play()
    {
        try { _ = PlaySoundW(_wav, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT); }
        catch { }
    }

    /// <summary>One knock per (frequency, start time in seconds).</summary>
    public static Tone Wood(double amplitude, params (double Freq, double At)[] knocks)
    {
        const double length = 0.22, attack = 0.004, decay = 22, fade = 0.01;
        double total = knocks.Max(k => k.At) + length;
        var samples = new short[(int)(Rate * total)];

        for (int i = 0; i < samples.Length; i++)
        {
            double t = (double)i / Rate, v = 0;
            foreach (var (freq, at) in knocks)
            {
                double x = t - at;
                if (x < 0 || x > length) continue;
                double env = Math.Min(1, x / attack) * Math.Exp(-x * decay)
                             * Math.Min(1, (length - x) / fade);   // never end on a click
                v += env * (Math.Sin(2 * Math.PI * freq * x)
                            + 0.18 * Math.Sin(2 * Math.PI * freq * 2.76 * x));
            }
            samples[i] = (short)(Math.Clamp(v * amplitude, -1, 1) * short.MaxValue);
        }
        return new Tone(ToWav(samples));
    }

    private static byte[] ToWav(short[] samples)
    {
        int data = samples.Length * 2;
        using var ms = new MemoryStream(44 + data);
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + data); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);   // PCM, mono
        w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(data);
        foreach (var s in samples) w.Write(s);
        return ms.ToArray();
    }
}

internal static class Log
{
    private static readonly string Dir = AppInfo.DataDir;

    public static string FilePath => Path.Combine(Dir, AppInfo.Name + ".log");

    private static readonly Lock Gate = new();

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
            "return" => "Enter",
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
/// "Start with Windows" via the per-user Run key. Deliberately not Task Scheduler: the registry
/// needs no elevation to set. The cost is that a process started this way is never elevated, so
/// the global hotkey cannot fire while an elevated window has focus - Task Scheduler with
/// "run with highest privileges" is still the answer for that, and the README says so.
/// </summary>
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = AppInfo.Name;
    private const string LegacyValueName = "recorder";

    private static string CommandLine =>
        "\"" + Environment.ProcessPath?.Replace("\"", string.Empty) + "\"";

    /// <summary>On by either route: the Run key, or the elevated task (<see cref="ElevatedStartup"/>).</summary>
    public static bool IsEnabled() => RunValueSet() || ElevatedStartup.Exists;

    /// <summary>True when it starts as administrator, through the scheduled task.</summary>
    public static bool IsElevated => ElevatedStartup.Exists;

    private static bool RunValueSet()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            var v = k?.GetValue(ValueName) as string;
            return !string.IsNullOrEmpty(v);
        }
        catch { return false; }
    }

    /// <summary>
    /// For a copy running as administrator: a Run entry would start the next one without, so it
    /// becomes the elevated task. Restart as administrator then lasts past the next login.
    /// Returns what it did, or null.
    /// </summary>
    public static string? UpgradeToElevated()
    {
        if (!RunValueSet() || ElevatedStartup.Exists) return null;
        if (!ElevatedStartup.TryCreate(out var err)) return "could not make Start with Windows elevated: " + err;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            k?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch { }
        return "Start with Windows now starts it as administrator (scheduled task instead of the Run key)";
    }

    /// <summary>
    /// Moves a "Start with Windows" entry made under the old name (pointing at the old
    /// recorder.exe) to the new name and this exe. Tray mode only: a command-line run from a
    /// build folder must not repoint login at itself. Returns what it did, or null.
    /// </summary>
    public static string? MigrateLegacy()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k?.GetValue(LegacyValueName) is not string old) return null;
            k.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            if (string.IsNullOrEmpty(Environment.ProcessPath)) return "removed the old Run entry";
            k.SetValue(ValueName, CommandLine);
            return $"moved Start with Windows from {old} to {CommandLine}";
        }
        catch (Exception ex) { return "could not migrate the Run entry: " + ex.Message.Split('\n')[0]; }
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
                // Running as administrator: start that way next time too, which only the task can.
                if (ElevationWatch.SelfElevated)
                {
                    if (!ElevatedStartup.TryCreate(out error)) return false;
                    k.DeleteValue(ValueName, throwOnMissingValue: false);
                }
                else
                {
                    k.SetValue(ValueName, CommandLine);
                }
            }
            else
            {
                k.DeleteValue(ValueName, throwOnMissingValue: false);
                if (ElevatedStartup.Exists && !ElevatedStartup.TryDelete(out error)) return false;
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
