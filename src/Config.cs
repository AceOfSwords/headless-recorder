using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Recorder;

internal sealed class OutputCfg
{
    public string Directory { get; set; } = "%USERPROFILE%/Videos/Recordings";
    public string Filename { get; set; } = "{date}_{time}_{window}";
    public string RecordExt { get; set; } = "mkv";
    public string? DeliverExt { get; set; } = "mp4";
    public bool KeepRecordFile { get; set; }

    /// <summary>
    /// Refuse to start, and stop cleanly mid-recording, when the output drive drops below this
    /// many gigabytes free. 0 disables the check.
    ///
    /// Worth having because the files are large: 3440x1440x60 at cqp26 is about 165 MB per 30s,
    /// or 20 GB an hour. Running the drive dry kills ffmpeg mid-write, which is the one way to
    /// lose a recording that was otherwise fine.
    /// </summary>
    public double MinFreeGb { get; set; } = 2.0;

    /// <summary>
    /// Stop automatically after this many minutes. 0 means no limit.
    ///
    /// A forgotten recording is the other way to fill a disk, and it fails silently until the
    /// drive is full. A cap turns that into a finished file.
    /// </summary>
    public int MaxMinutes { get; set; }
}

/// <summary>
/// The on-screen readout shown while recording. It is excluded from the capture itself, so
/// what it says never ends up in the file - see Hud.cs.
/// </summary>
internal sealed class HudCfg
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// top_center (default), top_left, top_right, bottom_center, bottom_left, bottom_right.
    /// Centred on top by default: that is where your eyes already are in a game, and it is
    /// the one position that does not sit over a HUD corner the game itself is using.
    /// </summary>
    public string Corner { get; set; } = "top_center";

    public double Opacity { get; set; } = 0.75;
    public int Width { get; set; } = 470;
}

/// <summary>
/// Still captures. They always go to the clipboard; saving a PNG as well is off by default and
/// one tick in the tray menu turns it on.
/// </summary>
internal sealed class ScreenshotCfg
{
    public bool Save { get; set; }

    /// <summary>
    /// Empty means the recordings folder, and follows it when that changes; only a folder
    /// picked on purpose separates them. Read it through Config.ScreenshotDirectory.
    /// </summary>
    public string Directory { get; set; } = string.Empty;
    public string Filename { get; set; } = "{date}_{time}_{window}";

    /// <summary>Off by default: a pointer parked over the thing you wanted is the usual result.</summary>
    public bool DrawMouse { get; set; }
}

internal sealed class SelectorCfg
{
    public double Dim { get; set; } = 0.35;
    public int ClickThresholdPx { get; set; } = 5;
    public bool ShowSizeLabel { get; set; } = true;
}

internal enum CaptureBackend
{
    Ddagrab,
    Wgc,
}

internal sealed class CaptureCfg
{
    public int Fps { get; set; } = 60;

    /// <summary>Fallback display for non-interactive capture only; selection normally decides.</summary>
    public int Monitor { get; set; }

    /// <summary>
    /// auto (default), ddagrab or wgc. auto reads the backend out of the selected profile so
    /// switching backends is a one-line edit: a profile that reads from a pipe uses WGC, one
    /// that names ddagrab uses Desktop Duplication.
    /// </summary>
    public string Backend { get; set; } = "auto";

    /// <summary>
    /// Off by default, like screenshots: a pointer parked over the thing you wanted is the
    /// usual result. WGC reads it directly; a ddagrab profile gets it through {draw_mouse}.
    /// </summary>
    public bool DrawMouse { get; set; }

    /// <summary>
    /// WGC only: nv12 (default) or bgra, and what {pixfmt} expands to.
    ///
    /// nv12 converts on the GPU before the frame crosses the bus, halving the bytes at no cost
    /// in quality, because the encoder subsamples to 4:2:0 either way. bgra is the older path,
    /// kept because it needs no video-processor support at all. If nv12 cannot be set up the
    /// recorder falls back to bgra by itself and says so in the log.
    /// </summary>
    public string PixelFormat { get; set; } = "nv12";

    /// <summary>
    /// WGC only: capture at this fraction of the selected size, scaled on the GPU before
    /// readout. 1.0 is native.
    ///
    /// This is the one knob here that trades quality for throughput, so it is off by default.
    /// Below 1.0 the recording is genuinely softer - upscaling on playback hides the resample,
    /// it does not undo it - and fine text suffers first. 0.67 is about 4/9 of the pixels.
    /// </summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>Clamped so a typo cannot produce a one-pixel recording or an upscale.</summary>
    public double EffectiveScale => Math.Clamp(Scale <= 0 ? 1.0 : Scale, 0.25, 1.0);

    /// <summary>
    /// WGC only: what turns the captured BGRA into nv12. compute (default) is a small shader
    /// that averages each 2x2 block of colour; video is the driver's video processor, which on
    /// AMD keeps one pixel of the four and leaves coloured text visibly blotchier. video runs
    /// on the video hardware instead of the 3D engine, which is the only reason to choose it.
    /// If compute cannot be set up, video is used and the log says why.
    /// </summary>
    public string Converter { get; set; } = "compute";

    public bool UseComputeConverter =>
        !string.Equals(Converter?.Trim(), "video", StringComparison.OrdinalIgnoreCase);

    public bool WantNv12 =>
        !string.Equals(PixelFormat?.Trim(), "bgra", StringComparison.OrdinalIgnoreCase);
}

internal sealed class Config
{
    public OutputCfg Output { get; set; } = new();
    public SelectorCfg Selector { get; set; } = new();
    public HudCfg Hud { get; set; } = new();
    public CaptureCfg Capture { get; set; } = new();
    public ScreenshotCfg Screenshot { get; set; } = new();

    /// <summary>Where screenshots are saved: their own folder if one was set, else the recordings one.</summary>
    public string ScreenshotDirectory =>
        string.IsNullOrWhiteSpace(Screenshot.Directory) ? Output.Directory : Screenshot.Directory;

    public Dictionary<string, string> Hotkeys { get; set; } = new()
    {
        ["capture"] = DefaultCaptureHotkey,
        ["screenshot"] = DefaultScreenshotHotkey,
        ["screenshot_all"] = DefaultScreenshotAllHotkey,
        ["screenshot_window"] = DefaultScreenshotWindowHotkey,
        ["record_monitor_1"] = "Ctrl+Shift+7",
        ["record_monitor_2"] = "Ctrl+Shift+8",
        ["record_monitor_3"] = "Ctrl+Shift+9",
    };

    public const string DefaultCaptureHotkey = "Ctrl+Shift+5";
    public const string DefaultScreenshotHotkey = "Ctrl+Shift+4";
    public const string DefaultScreenshotAllHotkey = "Ctrl+Shift+1";
    public const string DefaultScreenshotWindowHotkey = "Ctrl+Shift+2";

    /// <summary>
    /// The combo for a hotkey, falling back to the built-in default when the config does not
    /// name one - which a config written before screenshots existed never does.
    /// </summary>
    public string HotkeyFor(string name, string fallback) =>
        Hotkeys.TryGetValue(name, out var combo) && !string.IsNullOrWhiteSpace(combo) ? combo : fallback;
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string Profile { get; set; } = "wgc";
    public string? Finalize { get; set; } = "-i {in} -c copy -movflags +faststart {out}";

    /// <summary>
    /// Per-profile finalize templates. HEVC in MP4 needs -tag:v hvc1 or QuickTime and Safari
    /// refuse it, and that same tag is wrong for H.264, so one global template cannot serve both.
    /// </summary>
    public Dictionary<string, string> FinalizeOverrides { get; set; } = new();

    public Dictionary<string, object> Profiles { get; set; } = new();

    public string? FinalizeFor(string profileName) =>
        FinalizeOverrides.TryGetValue(profileName, out var t) ? t : Finalize;

    /// <summary>
    /// WGC only: whether this profile's frames go through the GPU nv12 converter. nv12 keeps
    /// one colour sample per 2x2 block, so a profile that encodes 4:4:4 (-pix_fmt yuv444p,
    /// for sharp ClearType text) would be encoding colour that is already gone. Such a profile
    /// gets bgra whatever capture.pixel_format says.
    /// </summary>
    public bool WantNv12For(string profileName)
    {
        if (!Capture.WantNv12) return false;
        try { return !ProfileArgs(profileName).Any(a => a.Contains("yuv444", StringComparison.OrdinalIgnoreCase)); }
        catch { return true; }
    }

    /// <summary>
    /// Which capture path a profile wants. Derived from its argv unless capture.backend forces
    /// it, so the profile and the backend can never disagree: "-i -" means frames arrive on a
    /// pipe from WgcCapture, a ddagrab= source means FFmpeg captures for itself.
    /// </summary>
    public CaptureBackend BackendFor(string profileName)
    {
        switch (Capture.Backend?.Trim().ToLowerInvariant())
        {
            case "wgc": return CaptureBackend.Wgc;
            case "ddagrab": return CaptureBackend.Ddagrab;
        }

        var args = ProfileArgs(profileName);
        if (args.Any(a => a.StartsWith("ddagrab", StringComparison.OrdinalIgnoreCase)))
            return CaptureBackend.Ddagrab;

        // "-i -" reads the video from our pipe.
        for (int i = 0; i < args.Count - 1; i++)
            if (args[i] == "-i" && args[i + 1] == "-") return CaptureBackend.Wgc;

        return CaptureBackend.Ddagrab;
    }

    public static string DefaultPath =>
        Path.Combine(AppContext.BaseDirectory, AppInfo.ConfigFileName);

    /// <summary>
    /// Writes the built-in default config to <paramref name="path"/> if nothing is there, so a
    /// bare exe is a complete install: run it once and the yaml appears beside it, already
    /// containing every comment and measured note.
    ///
    /// Only ever creates. An existing file is never touched, never merged, never "upgraded" -
    /// this file is hand-edited and losing those edits to a silent rewrite would be far worse
    /// than missing a new default. Returns true if it wrote one.
    /// </summary>
    public static bool WriteDefaultIfMissing(string path, out string? error)
    {
        error = null;
        try
        {
            if (File.Exists(path)) return false;

            var asm = typeof(Config).Assembly;
            var name = Array.Find(asm.GetManifestResourceNames(),
                                  n => n.EndsWith(AppInfo.ConfigFileName, StringComparison.OrdinalIgnoreCase));
            if (name == null) { error = "no default config is embedded in this build"; return false; }

            using var src = asm.GetManifestResourceStream(name);
            if (src == null) { error = "the embedded default config could not be opened"; return false; }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // Written to a temporary name and moved into place, so an interrupted first run
            // cannot leave a half-written config that then fails to parse.
            var tmp = path + ".new";
            using (var dst = File.Create(tmp)) src.CopyTo(dst);
            File.Move(tmp, path);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message.Split('\n')[0];
            return false;
        }
    }

    /// <summary>
    /// Rewrites the single `profile:` line in the config file, leaving every comment, every
    /// profile body and the rest of the file untouched.
    ///
    /// A line edit rather than a serialize-and-write on purpose: round-tripping through
    /// YamlDotNet would reformat the file and discard every comment in it, and this config is
    /// mostly comments recording what was measured and why. Losing those to a menu click would
    /// be a bad trade.
    /// </summary>
    public static bool TrySetProfileInFile(string path, string profileName, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path)) { error = "the config file no longer exists"; return false; }

            var lines = File.ReadAllLines(path);
            int found = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                // Top level only: an indented `profile:` would belong to something else.
                if (lines[i].StartsWith("profile:", StringComparison.Ordinal)) { found = i; break; }
            }
            if (found < 0) { error = "no top-level 'profile:' line to change"; return false; }

            // Keep any trailing comment on that line.
            var original = lines[found];
            int hash = original.IndexOf('#');
            var trailing = hash >= 0 ? "   " + original[hash..] : string.Empty;
            lines[found] = $"profile: {profileName}{trailing}";

            var tmp = path + ".new";
            File.WriteAllLines(tmp, lines);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message.Split('\n')[0];
            return false;
        }
    }

    /// <summary>
    /// Rewrites the `directory:` line under `output:`. Same line-edit approach, and for the
    /// same reason, as <see cref="TrySetProfileInFile"/>: the file is mostly comments.
    /// </summary>
    public static bool TrySetOutputDirectoryInFile(string path, string directory, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path)) { error = "the config file no longer exists"; return false; }

            var lines = File.ReadAllLines(path);
            bool inOutput = false;
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#'))
                    inOutput = line.StartsWith("output:", StringComparison.Ordinal);

                if (!inOutput || !line.TrimStart().StartsWith("directory:", StringComparison.Ordinal))
                    continue;

                // Forward slashes: they work everywhere in .NET and need no YAML escaping,
                // which a Windows path pasted verbatim would.
                var value = directory.Replace('\\', '/');
                lines[i] = $"  directory: \"{value}\"";

                var tmp = path + ".new";
                File.WriteAllLines(tmp, lines);
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            error = "no 'directory:' line under 'output:' to change";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message.Split('\n')[0];
            return false;
        }
    }

    /// <summary>
    /// Sets one `key: value` under a top-level `section:`, by line edit like the setters above,
    /// so every comment survives. A missing key is added under the section, and a missing
    /// section is appended to the end of the file: a config written before the section existed
    /// gets exactly the one setting that was changed, not a rewrite.
    /// <paramref name="yamlValue"/> is written verbatim, so quote strings yourself.
    /// </summary>
    public static bool TrySetInFile(string path, string section, string key, string yamlValue,
                                    out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path)) { error = "the config file no longer exists"; return false; }

            var lines = File.ReadAllLines(path).ToList();
            int sectionAt = lines.FindIndex(l => l.StartsWith(section + ":", StringComparison.Ordinal));
            if (sectionAt < 0)
            {
                lines.Add(string.Empty);
                lines.Add(section + ":");
                lines.Add($"  {key}: {yamlValue}");
            }
            else
            {
                int end = sectionAt + 1;
                while (end < lines.Count &&
                       (lines[end].Length == 0 || char.IsWhiteSpace(lines[end][0]) || lines[end].StartsWith('#')))
                    end++;

                int keyAt = -1;
                for (int i = sectionAt + 1; i < end; i++)
                    if (lines[i].TrimStart().StartsWith(key + ":", StringComparison.Ordinal) &&
                        lines[i].Length - lines[i].TrimStart().Length == 2)
                    { keyAt = i; break; }

                if (keyAt >= 0)
                {
                    int hash = lines[keyAt].IndexOf(" #", StringComparison.Ordinal);
                    var trailing = hash >= 0 && !yamlValue.Contains('#') ? "   " + lines[keyAt][(hash + 1)..] : string.Empty;
                    lines[keyAt] = $"  {key}: {yamlValue}{trailing}";
                }
                else
                {
                    lines.Insert(sectionAt + 1, $"  {key}: {yamlValue}");
                }
            }

            var tmp = path + ".new";
            File.WriteAllLines(tmp, lines);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message.Split('\n')[0];
            return false;
        }
    }

    public static Config Load(string path, out string? error)
    {
        error = null;
        try
        {
            var text = ReadWithRetry(path);
            var yaml = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();
            var cfg = yaml.Deserialize<Config>(text);
            if (cfg == null) { error = "config deserialized to null"; return new Config(); }
            if (cfg.Profiles.Count == 0) error = "no profiles defined";
            else if (!cfg.Profiles.ContainsKey(cfg.Profile))
                error = $"selected profile '{cfg.Profile}' is not defined";
            return cfg;
        }
        catch (Exception ex)
        {
            error = ex.Message.Split('\n')[0];
            return new Config();
        }
    }

    // The editor may still hold a write lock the instant FileSystemWatcher fires.
    private static string ReadWithRetry(string path)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                return sr.ReadToEnd();
            }
            catch (IOException) when (i < 10)
            {
                Thread.Sleep(60);
            }
        }
    }

    /// <summary>Raw argv for a profile: a folded string, or a YAML list used verbatim.</summary>
    public List<string> ProfileArgs(string name)
    {
        if (!Profiles.TryGetValue(name, out var raw))
            throw new InvalidOperationException($"profile '{name}' not found");

        return raw switch
        {
            string s => Tokenize(s),
            IEnumerable<object> list => list.Select(o => o?.ToString() ?? string.Empty).ToList(),
            _ => throw new InvalidOperationException($"profile '{name}' must be a string or a list")
        };
    }

    /// <summary>
    /// Splits an ffmpeg argument string into argv, honouring quotes. No shell is ever
    /// invoked, so this is the only place quoting is interpreted.
    /// </summary>
    public static List<string> Tokenize(string s)
    {
        var args = new List<string>();
        var cur = new StringBuilder();
        char quote = '\0';
        bool has = false;

        foreach (char c in s)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else cur.Append(c);
                continue;
            }
            if (c == '"' || c == '\'') { quote = c; has = true; continue; }
            if (char.IsWhiteSpace(c))
            {
                if (has) { args.Add(cur.ToString()); cur.Clear(); has = false; }
                continue;
            }
            cur.Append(c);
            has = true;
        }
        if (has) args.Add(cur.ToString());
        return args;
    }

    public static string Expand(string template, IReadOnlyDictionary<string, string> vars)
    {
        var sb = new StringBuilder(template);
        foreach (var (k, v) in vars) sb.Replace("{" + k + "}", v);
        return sb.ToString();
    }

    private static readonly char[] Invalid =
        Path.GetInvalidFileNameChars().Concat(new[] { '\r', '\n', '\t' }).Distinct().ToArray();

    /// <summary>
    /// Window titles go straight into filenames, so they need scrubbing - and OS validity is
    /// not the bar. Path.GetInvalidFileNameChars() accepts plenty of characters that make a
    /// filename unusable in practice: a real recording here came out named
    /// "2026-08-29_143133_✳ Headless recorder foundation.mp4", because U+2733 (an editor
    /// glyph in the title bar) is a perfectly legal filename character.
    ///
    /// So symbols, emoji, control and format characters are dropped, while LETTERS IN EVERY
    /// SCRIPT are kept: a Cyrillic or CJK window title should produce a Cyrillic or CJK
    /// filename, not an empty one. Math and currency symbols survive too, so C++ stays C++.
    ///
    /// Iteration is by rune rather than by char, which matters twice over: an astral-plane
    /// emoji is classified and dropped as one unit instead of two stray surrogates, and the
    /// length cap can no longer slice a surrogate pair in half and leave an unpaired one.
    /// </summary>
    public static string SanitizeForFilename(string s, int maxLength = 60)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;

        var sb = new StringBuilder(s.Length);
        bool lastSpace = false;

        foreach (var rune in s.EnumerateRunes())
        {
            if (Drop(rune))
            {
                // Becomes a separator rather than vanishing, so "Foo✳Bar" reads as
                // "Foo Bar" instead of "FooBar". The collapse below tidies up the runs.
                if (lastSpace || sb.Length == 0) continue;
                lastSpace = true;
                sb.Append(' ');
                continue;
            }
            lastSpace = false;
            sb.Append(rune.ToString());
        }

        var outp = sb.ToString().Trim();

        if (outp.Length > maxLength)
        {
            int cut = maxLength;
            if (char.IsHighSurrogate(outp[cut - 1])) cut--;   // never split a pair
            outp = outp[..cut].TrimEnd();
        }

        // Windows silently rejects trailing dots and spaces.
        return outp.TrimEnd('.', ' ');
    }

    private static bool Drop(System.Text.Rune r)
    {
        if (r.IsBmp && Invalid.Contains((char)r.Value)) return true;
        if (System.Text.Rune.IsWhiteSpace(r)) return true;

        // Variation selectors are Nonspacing marks, so they survive the category test below,
        // and would be left behind as invisible junk once their emoji is gone.
        if (r.Value is >= 0xFE00 and <= 0xFE0F) return true;

        return System.Text.Rune.GetUnicodeCategory(r) switch
        {
            System.Globalization.UnicodeCategory.Control or
            System.Globalization.UnicodeCategory.Format or
            System.Globalization.UnicodeCategory.Surrogate or
            System.Globalization.UnicodeCategory.PrivateUse or
            System.Globalization.UnicodeCategory.OtherNotAssigned or
            System.Globalization.UnicodeCategory.OtherSymbol or
            System.Globalization.UnicodeCategory.ModifierSymbol => true,
            _ => false,
        };
    }
}
