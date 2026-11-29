using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Recorder;

/// <summary>
/// Raised instead of the bare Win32Exception Process.Start would give, so the tray can tell
/// "ffmpeg is not installed" apart from every other way a recording can fail to start.
/// </summary>
internal sealed class FfmpegNotFoundException(string message) : FileNotFoundException(message);

/// <summary>
/// Finds ffmpeg.exe. Everything that runs ffmpeg goes through here.
///
/// A bare name in ffmpeg_path - the default, "ffmpeg" - is looked for beside headless-recorder.exe, in
/// the ffmpeg folder a download creates, and then on PATH, in that order. That first stop is
/// what makes "unzip both into one folder" a working install for someone who has never heard
/// of PATH. An explicit path is honoured exactly and never second-guessed: if you point at a
/// specific build, you get that build or an error, not a different one found somewhere else.
/// </summary>
internal static class FfmpegLocator
{
    /// <summary>Where a download goes when the exe's own folder is writable.</summary>
    public static string AppDir => Path.Combine(AppContext.BaseDirectory, "ffmpeg");

    /// <summary>Where it goes when it is not, e.g. an install under Program Files.</summary>
    public static string UserDir => Path.Combine(AppInfo.DataDir, "ffmpeg");

    public static string? Resolve(string? configured)
    {
        var name = string.IsNullOrWhiteSpace(configured)
            ? "ffmpeg"
            : Environment.ExpandEnvironmentVariables(configured.Trim());

        if (Path.IsPathRooted(name) || name.IndexOfAny(['\\', '/']) >= 0)
            return ExistingExe(name);

        foreach (var dir in SearchDirs())
        {
            var hit = ExistingExe(Path.Combine(dir, name));
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>The exception to throw when <see cref="Resolve"/> came back empty.</summary>
    public static FfmpegNotFoundException NotFound(string? configured)
    {
        var name = string.IsNullOrWhiteSpace(configured) ? "ffmpeg" : configured.Trim();
        return Path.IsPathRooted(name) || name.IndexOfAny(['\\', '/']) >= 0
            ? new FfmpegNotFoundException($"ffmpeg_path points at {name}, which does not exist")
            : new FfmpegNotFoundException(
                "ffmpeg was not found beside headless-recorder.exe, in its ffmpeg folder, or on PATH");
    }

    private static IEnumerable<string> SearchDirs()
    {
        yield return AppContext.BaseDirectory;
        yield return AppDir;
        yield return UserDir;
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return dir.Trim('"');
    }

    private static string? ExistingExe(string path)
    {
        try
        {
            if (File.Exists(path)) return Path.GetFullPath(path);
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path + ".exe"))
                return Path.GetFullPath(path + ".exe");
        }
        catch
        {
            // A malformed PATH entry is somebody else's problem; skip it.
        }
        return null;
    }
}

/// <summary>
/// Fetches a prebuilt FFmpeg from the FFmpeg-Builds GitHub releases (the same files BtbN
/// publishes - identical checksums). Served from GitHub's CDN, which is far faster than
/// gyan.dev, and the "gpl-shared" variant is 92 MB against 205 MB for the static one: same
/// ffmpeg, split into ffmpeg.exe plus its DLLs. Every encoder the profiles name - hevc_amf,
/// hevc_nvenc, hevc_qsv, libx264 - is in it, so one download serves whatever GPU is there.
///
/// The newest STABLE release branch is picked from the release's checksums.sha256, which
/// names every asset; the nightly master build is deliberately skipped. The zip is verified
/// against that checksum. Both come from the same release over HTTPS, so this catches a
/// truncated or corrupted download, not a compromised repository.
///
/// Only bin/ffmpeg.exe, the DLLs beside it and the licence are kept; ffprobe, ffplay, headers
/// and docs are not needed.
/// </summary>
internal static partial class FfmpegDownload
{
    private const string ReleaseUrl = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/";

    /// <summary>For the prompt. 92 MB when this was written.</summary>
    public const string SizeHint = "about 90 MB";

    [GeneratedRegex(@"^(?<sha>[0-9a-f]{64})\s+\*?(?<name>ffmpeg-n(?<major>\d+)\.(?<minor>\d+)-latest-win64-gpl-shared-[\d.]+\.zip)\s*$",
                    RegexOptions.Multiline)]
    private static partial Regex StableSharedAsset();

    /// <summary>The folder a download would land in: beside the exe if that is writable.</summary>
    public static string Destination()
    {
        try
        {
            Directory.CreateDirectory(FfmpegLocator.AppDir);
            var probe = Path.Combine(FfmpegLocator.AppDir, $".write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return FfmpegLocator.AppDir;
        }
        catch
        {
            return FfmpegLocator.UserDir;
        }
    }

    /// <summary>Returns the path of the installed ffmpeg.exe. Reports progress as 0-100.</summary>
    public static async Task<string> RunAsync(Action<int> progress, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.Name);

        var sums = await http.GetStringAsync(ReleaseUrl + "checksums.sha256", ct).ConfigureAwait(false);
        var pick = StableSharedAsset().Matches(sums)
                       .OrderByDescending(m => int.Parse(m.Groups["major"].Value, CultureInfo.InvariantCulture))
                       .ThenByDescending(m => int.Parse(m.Groups["minor"].Value, CultureInfo.InvariantCulture))
                       .FirstOrDefault()
                   ?? throw new InvalidDataException("the FFmpeg-Builds release lists no stable win64 build");
        var assetName = pick.Groups["name"].Value;
        var expected = pick.Groups["sha"].Value;

        var dest = Destination();
        Directory.CreateDirectory(dest);
        var zipPath = Path.Combine(dest, "ffmpeg-download.zip.part");

        try
        {
            await DownloadVerifiedAsync(http, ReleaseUrl + assetName, expected, zipPath, progress, ct)
                .ConfigureAwait(false);

            using var zip = ZipFile.OpenRead(zipPath);
            var bin = zip.Entries
                .Where(e => e.FullName.Count(c => c == '/') == 2 &&
                            e.FullName.Split('/')[1].Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                            (e.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                             e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (!bin.Any(e => e.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"{assetName} has no bin/ffmpeg.exe in it");

            // DLLs first and ffmpeg.exe last, each written beside its target and moved into
            // place: the locator keys on ffmpeg.exe, so it must never be found before the
            // libraries it loads are all there.
            foreach (var e in bin.OrderBy(e => e.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)))
            {
                var target = Path.Combine(dest, e.Name);
                e.ExtractToFile(target + ".new", overwrite: true);
                File.Move(target + ".new", target, overwrite: true);
            }

            // ffmpeg is GPL; its licence travels with it.
            var licence = zip.Entries.FirstOrDefault(e =>
                e.Name.Equals("LICENSE.txt", StringComparison.OrdinalIgnoreCase) &&
                e.FullName.Count(c => c == '/') == 1);
            licence?.ExtractToFile(Path.Combine(dest, "LICENSE.txt"), overwrite: true);

            return Path.Combine(dest, "ffmpeg.exe");
        }
        finally
        {
            try { File.Delete(zipPath); } catch { }
        }
    }

    /// <summary>
    /// Streams <paramref name="url"/> to <paramref name="path"/>, hashing as it goes, and throws
    /// if the SHA-256 is not <paramref name="expectedSha256"/>. Progress is reported as 0-100.
    /// </summary>
    public static async Task DownloadVerifiedAsync(HttpClient http, string url, string expectedSha256,
                                                   string path, Action<int> progress, CancellationToken ct)
    {
        string actual;
        using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                                    .ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;

            var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (src.ConfigureAwait(false))
            {
                var dst = File.Create(path);
                await using (dst.ConfigureAwait(false))
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buf = new byte[1 << 20];
                    long done = 0;
                    int last = -1, n;
                    while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        sha.AppendData(buf, 0, n);
                        done += n;
                        if (total > 0)
                        {
                            int pct = (int)(done * 100 / total);
                            if (pct != last) { last = pct; progress(pct); }
                        }
                    }
                    actual = Convert.ToHexStringLower(sha.GetHashAndReset());
                }
            }
        }

        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{Path.GetFileName(new Uri(url).LocalPath)} did not match its expected checksum");
    }
}

/// <summary>
/// Installs screen-capture-recorder, which is what provides the virtual-audio-capturer
/// DirectShow device the profiles record system audio from.
///
/// It cannot be portable: ffmpeg only sees DirectShow devices that are registered with
/// Windows, and registering one is what the installer is for. So this is a download plus one
/// admin prompt, nothing cleverer.
///
/// The project publishes no checksum, so the version is PINNED along with the SHA-256 measured
/// when it was pinned. A newer release, or a replaced file, is refused rather than run with
/// admin rights unverified; moving to a newer version is a deliberate edit of both constants.
/// The installer is unsigned, so Windows' prompt names an unknown publisher.
/// </summary>
internal static class AudioAddon
{
    private const string InstallerUrl =
        "https://github.com/rdp/screen-capture-recorder-to-video-windows-free/releases/download/" +
        "v0.13.3/Setup.Screen.Capturer.Recorder.v0.13.3.exe";
    private const string InstallerSha256 = "263e1bfdfc057beff5553fe6398ff0c578f95f33469175a924d8395dc03d85ae";

    public const string Name = "screen-capture-recorder";
    public const string SizeHint = "about 58 MB";

    /// <summary>Raised when the user said no to Windows' admin prompt.</summary>
    public sealed class DeclinedException() : Exception("the Windows permission prompt was declined");

    public static async Task InstallAsync(Action<int> progress, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.Name);

        // A fresh folder of its own: an installer run from a shared temp directory can pick up
        // whatever DLLs happen to be lying next to it.
        var dir = Path.Combine(Path.GetTempPath(), AppInfo.Name + "-audio-addon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var setup = Path.Combine(dir, "setup.exe");
        try
        {
            await FfmpegDownload.DownloadVerifiedAsync(http, InstallerUrl, InstallerSha256, setup, progress, ct)
                .ConfigureAwait(false);

            // Inno Setup's silent switches: no wizard pages, no message boxes, never reboot.
            // "runas" is what raises the admin prompt.
            var psi = new System.Diagnostics.ProcessStartInfo(setup,
                "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = dir,
            };

            System.Diagnostics.Process? p;
            try { p = System.Diagnostics.Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new DeclinedException();   // ERROR_CANCELLED
            }
            if (p == null) throw new InvalidOperationException("the installer did not start");

            using (p)
            {
                await p.WaitForExitAsync(ct).ConfigureAwait(false);
                if (p.ExitCode != 0)
                    throw new InvalidOperationException($"the installer failed (exit code {p.ExitCode})");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// "No" is remembered, so a PC set to start recorder with Windows is not asked on every
    /// boot. The tray menu still offers it.
    /// </summary>
    private static string DeclinedMarker => Path.Combine(AppInfo.DataDir, "audio-addon-declined");

    public static bool WasDeclined => File.Exists(DeclinedMarker);

    public static void RememberDeclined()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DeclinedMarker)!);
            File.WriteAllText(DeclinedMarker, DateTime.Now.ToString("O", CultureInfo.InvariantCulture));
        }
        catch { }
    }
}

/// <summary>
/// What this particular PC can actually do, as opposed to what the profiles assume.
///
/// The profiles were tuned on one AMD machine and name hevc_amf and the virtual-audio-capturer
/// DirectShow device outright. On anyone else's PC either may be missing, and ffmpeg's answer
/// to both is to exit before recording a frame. This finds out in advance:
///
/// ENCODERS are tested by encoding three frames, not by reading ffmpeg -encoders. That list
/// is what the BUILD supports, so an AMF encoder shows up on an NVIDIA machine and the reverse;
/// only opening the hardware tells you whether it is there. Each test takes 50-200 ms and the
/// answer cannot change while the app runs, so it is cached for the process lifetime.
///
/// AUDIO DEVICES are listed via dshow. A profile whose dshow audio device is not installed has
/// that input dropped, so the recording still happens, silently, rather than not at all.
/// </summary>
internal static partial class MachineProbe
{
    [GeneratedRegex("\"(?<name>[^\"]+)\"\\s+\\((?<kind>audio|video|none)[^)]*\\)")]
    private static partial Regex DshowDevicePattern();

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, bool> Encoders = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string>? _audioDevices;
    private static string? _probedExe;

    /// <summary>
    /// Tests every encoder any profile names, and re-lists audio devices. Blocking; call it off
    /// the UI thread. Encoders already tested are not tested again, so re-running this after a
    /// config edit only costs anything for an encoder that edit introduced.
    /// </summary>
    public static void Refresh(Config cfg)
    {
        var exe = FfmpegLocator.Resolve(cfg.FfmpegPath);
        if (exe == null) return;
        bool newExe = false;

        lock (Gate)
        {
            // A different ffmpeg can support different encoders.
            if (!string.Equals(exe, _probedExe, StringComparison.OrdinalIgnoreCase))
            {
                Encoders.Clear();
                _probedExe = exe;
                newExe = true;
            }
        }
        if (newExe) Log.Write($"ffmpeg: {exe} - {FfmpegVersion(cfg)}");

        var wanted = cfg.Profiles.Keys
            .SelectMany(p => { try { return VideoEncoders(cfg.ProfileArgs(p)); } catch { return []; } })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var enc in wanted)
        {
            lock (Gate) { if (Encoders.ContainsKey(enc)) continue; }
            bool works = TestEncoder(cfg, enc, out var why);
            lock (Gate) Encoders[enc] = works;
            Log.Write($"encoder {enc}: " + (works ? "works" : "NOT AVAILABLE on this PC" + (why.Length > 0 ? " - ffmpeg said: " + why : "")));
        }

        var devices = ListAudioDevices(cfg);
        lock (Gate) _audioDevices = devices;
    }

    /// <summary>true or false once tested; null if it has not been.</summary>
    public static bool? EncoderWorks(string encoder)
    {
        lock (Gate) return Encoders.TryGetValue(encoder, out var ok) ? ok : null;
    }

    /// <summary>The first encoder a profile names that is known not to work here, if any.</summary>
    public static string? BrokenEncoder(Config cfg, string profile)
    {
        try { return VideoEncoders(cfg.ProfileArgs(profile)).FirstOrDefault(e => EncoderWorks(e) == false); }
        catch { return null; }
    }

    /// <summary>Every encoder this profile names has been tested, and all of them work.</summary>
    public static bool KnownToWork(Config cfg, string profile)
    {
        try
        {
            var encs = VideoEncoders(cfg.ProfileArgs(profile));
            return encs.Count > 0 && encs.All(e => EncoderWorks(e) == true);
        }
        catch { return false; }
    }

    /// <summary>The dshow audio device this profile names that is not installed, if any.</summary>
    public static string? MissingAudioDevice(Config cfg, string profile)
    {
        try
        {
            AdaptArgs(cfg, cfg.ProfileArgs(profile), out var missing);
            return missing;
        }
        catch { return null; }
    }

    /// <summary>
    /// The profile argv with any dshow audio input that is not installed on this PC removed,
    /// so the recording goes ahead without sound instead of not at all. Everything else is
    /// passed through untouched: the profile is still the single source of truth for argv.
    /// </summary>
    public static List<string> AdaptArgs(Config cfg, List<string> args, out string? missingAudio)
    {
        missingAudio = null;

        HashSet<string>? devices;
        lock (Gate) devices = _audioDevices;
        if (devices == null)
        {
            // Not probed yet (a CLI mode, or a hotkey pressed in the first instant). Listing is
            // under 100 ms, so do it now rather than guess.
            devices = ListAudioDevices(cfg);
            lock (Gate) _audioDevices ??= devices;
        }
        if (devices == null) return args;   // could not tell; change nothing

        var result = new List<string>(args.Count);
        int inputStart = 0;   // first arg of the input currently being read
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "-i" && i + 1 < args.Count)
            {
                var src = args[i + 1];
                bool isDshow = false;
                for (int j = inputStart; j + 1 < i; j++)
                    if (args[j] == "-f" && args[j + 1].Equals("dshow", StringComparison.OrdinalIgnoreCase))
                        isDshow = true;

                if (isDshow && src.StartsWith("audio=", StringComparison.OrdinalIgnoreCase))
                {
                    var name = src["audio=".Length..];
                    if (!name.StartsWith('@') && !devices.Contains(name))
                    {
                        // Drop this input's options as well as the -i itself.
                        result.RemoveRange(result.Count - (i - inputStart), i - inputStart);
                        missingAudio = name;
                        i++;
                        inputStart = i + 1;
                        continue;
                    }
                }

                result.Add(args[i]);
                result.Add(src);
                i++;
                inputStart = i + 1;
                continue;
            }
            result.Add(args[i]);
        }
        return result;
    }

    /// <summary>The value of every -c:v / -codec:v / -vcodec in an argv.</summary>
    public static List<string> VideoEncoders(IReadOnlyList<string> args)
    {
        var list = new List<string>();
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] is "-c:v" or "-codec:v" or "-vcodec" &&
                !args[i + 1].Equals("copy", StringComparison.OrdinalIgnoreCase))
                list.Add(args[i + 1]);
        }
        return list;
    }

    /// <summary>
    /// A real three-frame encode. 1280x720, not a token size: a field log showed hevc_amf on an
    /// RX 9070 XT failing at 256x256 and 320x240 with only "NOT AVAILABLE" to show for it, and
    /// whether that was the size, the card or the FFmpeg build could not be told apart. A
    /// realistic size rules out the first, and <paramref name="why"/> carries FFmpeg's own
    /// error lines into the log for the rest. nv12 is what the WGC path usually sends.
    /// </summary>
    private static bool TestEncoder(Config cfg, string encoder, out string why)
    {
        why = string.Empty;
        try
        {
            var (ok, log) = Ffmpeg.RunToCompletion(cfg,
            [
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=30",
                "-frames:v", "3", "-pix_fmt", "nv12", "-c:v", encoder, "-f", "null", "-",
            ], 20000);
            if (!ok)
                why = string.Join(" | ", log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                            .Take(4));
            return ok;
        }
        catch (Exception ex)
        {
            why = ex.Message.Split('\n')[0];
            return false;
        }
    }

    /// <summary>The first line of ffmpeg -version, which names the build and its date.</summary>
    private static string FfmpegVersion(Config cfg)
    {
        try
        {
            var (_, log) = Ffmpeg.RunToCompletion(cfg, ["-hide_banner", "-version"], 10000);
            return log.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "version unknown";
        }
        catch { return "version unknown"; }
    }

    /// <summary>Installed dshow audio device names, or null if they could not be listed.</summary>
    private static HashSet<string>? ListAudioDevices(Config cfg)
    {
        try
        {
            // Always exits non-zero ("Error opening input file dummy"); the list is in the log.
            var (_, log) = Ffmpeg.RunToCompletion(cfg,
                ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"], 15000);

            var audio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool parsedAny = false;
            foreach (Match m in DshowDevicePattern().Matches(log))
            {
                parsedAny = true;
                if (m.Groups["kind"].Value == "audio") audio.Add(m.Groups["name"].Value);
            }

            // Nothing recognisable at all means the output format is not one we understand,
            // not that the machine has no devices. Say "unknown" so no input gets dropped.
            return parsedAny ? audio : null;
        }
        catch
        {
            return null;
        }
    }
}
