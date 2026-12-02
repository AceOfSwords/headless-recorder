using System.Diagnostics;
using System.Text;

namespace Recorder;

/// <summary>
/// A resolved capture rectangle, already monitor-local, clamped and even-aligned. Hwnd is set
/// only when a whole window was picked: the WGC backend can then capture that window directly
/// rather than the screen area it happens to occupy. ddagrab ignores it.
/// </summary>
internal sealed record CaptureTarget(int OutputIndex, Rectangle Local, string WindowTitle, string Mode,
                                     IntPtr Hwnd = default)
{
    /// <summary>
    /// Converts a virtual-desktop rectangle into something ddagrab will accept: offsets are
    /// relative to the output, the rect cannot leave the display, and 4:2:0 chroma needs even
    /// dimensions.
    /// </summary>
    public static CaptureTarget? FromVirtualRect(Rectangle virt, string title, string mode,
                                                 out string? error, IntPtr hwnd = default)
    {
        error = null;
        var mon = Monitors.ForRect(virt);

        var clamped = Rectangle.Intersect(virt, mon.Bounds);
        if (clamped.Width < 32 || clamped.Height < 32)
        {
            error = "selection is outside the display or too small";
            return null;
        }

        int x = clamped.X - mon.Bounds.X;
        int y = clamped.Y - mon.Bounds.Y;
        int w = clamped.Width;
        int h = clamped.Height;

        // Even offsets as well as even sizes: an odd offset shifts chroma siting in 4:2:0.
        x -= x & 1;
        y -= y & 1;
        w -= w & 1;
        h -= h & 1;

        if (x + w > mon.Bounds.Width) w = (mon.Bounds.Width - x) & ~1;
        if (y + h > mon.Bounds.Height) h = (mon.Bounds.Height - y) & ~1;

        if (w < 32 || h < 32)
        {
            error = $"selection too small after alignment ({w}x{h}, minimum 32x32)";
            return null;
        }

        return new CaptureTarget(mon.OutputIndex, new Rectangle(x, y, w, h), title, mode, hwnd);
    }
}

internal sealed class RecordingSession
{
    public required Process Proc { get; init; }
    public required string RecordPath { get; init; }
    public required string ProfileName { get; init; }
    public required CaptureTarget Target { get; init; }
    public required List<string> Args { get; init; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;

    /// <summary>Set only on the WGC backend, where we feed ffmpeg instead of it capturing.</summary>
    public WgcCapture? Wgc { get; set; }

    /// <summary>Set when the profile takes its sound from {audio}, our loopback pipe.</summary>
    public SystemAudio? Audio { get; set; }

    private readonly Queue<string> _stderr = new();
    private readonly Lock _lock = new();

    public void AppendStderr(string line)
    {
        lock (_lock)
        {
            _stderr.Enqueue(line);
            while (_stderr.Count > 300) _stderr.Dequeue();
        }
    }

    public string StderrTail()
    {
        lock (_lock) return string.Join(Environment.NewLine, _stderr);
    }
}

internal static partial class Ffmpeg
{
    /// <summary>ffmpeg's -stats lines; the LAST match is the final frame count.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"frame=\s*(\d+)")]
    private static partial System.Text.RegularExpressions.Regex FrameCountPattern();

    // -nostats suppresses the carriage-return progress spam that would otherwise dominate
    // the stderr ring buffer we keep for diagnostics.
    private static readonly string[] GlobalArgs = ["-hide_banner", "-nostats", "-loglevel", "info", "-y"];

    /// <summary>
    /// The smallest frame a profile's encoder is given; smaller selections are padded with
    /// black up to it (see GpuConverter). GPU encoders only: AMD's reject small frames, and one
    /// hung the driver on a 128x128 test frame. 640x360 is above every size seen failing and
    /// below every size seen working. x264 and the other CPU encoders take any size.
    /// </summary>
    public static Size MinFrameFor(Config cfg, string profileName)
    {
        var encoders = MachineProbe.VideoEncoders(cfg.ProfileArgs(profileName));
        bool gpu = encoders.Any(e => e.EndsWith("_amf", StringComparison.OrdinalIgnoreCase)
                                  || e.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase)
                                  || e.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase));
        return gpu ? new Size(640, 360) : Size.Empty;
    }

    public static Dictionary<string, string> Placeholders(Config cfg, CaptureTarget t) => new()
    {
        ["w"] = t.Local.Width.ToString(),
        ["h"] = t.Local.Height.ToString(),
        ["x"] = t.Local.X.ToString(),
        ["y"] = t.Local.Y.ToString(),
        ["monitor"] = t.OutputIndex.ToString(),
        ["fps"] = cfg.Capture.Fps.ToString(),
        ["draw_mouse"] = cfg.Capture.DrawMouse ? "1" : "0",
        // Overwritten for WGC once the capture exists and its real format is known.
        ["pixfmt"] = "bgra",
    };

    public static List<string> BuildArgs(Config cfg, string profileName, CaptureTarget t,
                                        string outputPath, string? pixelFormat = null,
                                        SystemAudio? audio = null, bool forDisplay = false)
    {
        var vars = Placeholders(cfg, t);
        if (pixelFormat != null) vars["pixfmt"] = pixelFormat;
        if (forDisplay && audio == null)
        {
            // --check shows the argv a recording would get, audio input included.
            vars["audio"] = "<audio pipe>";
            vars["arate"] = "48000";
            vars["achannels"] = "2";
        }
        var args = new List<string>(GlobalArgs);
        args.AddRange(ExpandProfile(cfg, profileName, vars, audio, keepAudioInput: forDisplay));
        args.Add(outputPath);
        return args;
    }

    /// <summary>
    /// The profile's argv with every placeholder filled in. {audio}, {arate} and {achannels}
    /// come from the running SystemAudio; with none - no playback device, or it would not
    /// open - the {audio} input is removed and the recording goes ahead without sound, the
    /// same rule as for a dshow device that is not installed.
    /// </summary>
    private static List<string> ExpandProfile(Config cfg, string profileName,
                                              Dictionary<string, string> vars, SystemAudio? audio,
                                              bool keepAudioInput = false)
    {
        var raw = ProfileArgsForThisMachine(cfg, profileName);
        if (audio != null)
        {
            vars["audio"] = audio.PipePath;
            vars["arate"] = audio.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            vars["achannels"] = audio.Channels.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (!keepAudioInput && UsesAudioPipe(raw))
        {
            raw = WithoutInput(raw, a => a.Contains("{audio}", StringComparison.Ordinal));
        }
        return raw.Select(a => Config.Expand(a, vars)).ToList();
    }

    /// <summary>True if the profile takes its sound from our loopback pipe.</summary>
    public static bool UsesAudioPipe(IEnumerable<string> rawArgs) =>
        rawArgs.Any(a => a.Contains("{audio}", StringComparison.Ordinal));

    /// <summary>
    /// The argv without the input whose -i value matches, and without that input's own options
    /// (everything since the previous input's -i), so nothing is left dangling.
    /// </summary>
    private static List<string> WithoutInput(List<string> args, Func<string, bool> isTarget)
    {
        var result = new List<string>(args.Count);
        int inputStart = 0;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "-i" && i + 1 < args.Count)
            {
                if (isTarget(args[i + 1]))
                    result.RemoveRange(result.Count - (i - inputStart), i - inputStart);
                else
                {
                    result.Add(args[i]);
                    result.Add(args[i + 1]);
                }
                i++;
                inputStart = i + 1;
                continue;
            }
            result.Add(args[i]);
        }
        return result;
    }

    /// <summary>
    /// Starts loopback capture if the profile wants it. A failure is logged and means no sound,
    /// never no recording.
    /// </summary>
    private static SystemAudio? OpenAudio(Config cfg, string profileName, bool zeroOnConnect)
    {
        if (!UsesAudioPipe(cfg.ProfileArgs(profileName))) return null;
        var audio = SystemAudio.TryStart(zeroOnConnect, out var err);
        Log.Write(audio != null
            ? $"audio: capturing system sound, {audio.Description}"
            : $"audio: cannot capture system sound ({err}); recording without sound");
        return audio;
    }

    /// <summary>
    /// The profile's argv minus any dshow audio input this PC does not have - see
    /// MachineProbe. Without that the whole recording fails for want of its sound.
    /// </summary>
    private static List<string> ProfileArgsForThisMachine(Config cfg, string profileName)
    {
        var args = MachineProbe.AdaptArgs(cfg, cfg.ProfileArgs(profileName), out var missing);
        if (missing != null)
            Log.Write($"audio device '{missing}' is not installed; profile '{profileName}' " +
                      "records without sound");
        return args;
    }

    private static ProcessStartInfo MakePsi(Config cfg, IEnumerable<string> args)
    {
        var exe = FfmpegLocator.Resolve(cfg.FfmpegPath) ?? throw FfmpegLocator.NotFound(cfg.FfmpegPath);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,   // required: graceful stop writes "q" here
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public static RecordingSession Start(Config cfg, string profileName, CaptureTarget t,
                                        string outputPath, EventHandler? onExited = null)
    {
        return cfg.BackendFor(profileName) == CaptureBackend.Wgc
            ? StartWgc(cfg, profileName, t, outputPath, onExited)
            : StartDdagrab(cfg, profileName, t, outputPath, onExited);
    }

    /// <summary>
    /// WGC captures in-process, so the frame size is whatever the capture item turns out to be
    /// and is only known once it exists. The capture is therefore created BEFORE the argv is
    /// built, and its real dimensions feed the {w}/{h} placeholders that -video_size needs.
    /// </summary>
    private static RecordingSession StartWgc(Config cfg, string profileName, CaptureTarget t,
                                             string outputPath, EventHandler? onExited)
    {
        bool nv12 = cfg.WantNv12For(profileName);
        if (cfg.Capture.WantNv12 && !nv12)
            Log.Write($"wgc: {profileName} encodes 4:4:4, so capturing bgra (nv12 would halve the colour detail)");
        var cap = WgcCapture.Create(t, cfg.Capture.DrawMouse,
                                    nv12, cfg.Capture.EffectiveScale,
                                    cfg.Capture.Fps,
                                    computeConvert: cfg.Capture.UseComputeConverter,
                                    minSize: MinFrameFor(cfg, profileName));
        SystemAudio? audio = null;
        try
        {
            audio = OpenAudio(cfg, profileName, zeroOnConnect: false);
            // Video time zero is when ffmpeg read the first frame; audio starts its clock there.
            if (audio != null) cap.FirstFrameWritten += audio.SetTimeZero;

            var effective = t with { Local = new Rectangle(0, 0, cap.Width, cap.Height) };
            // cap.PixelFormat, not the config: if the GPU converter failed we fell back to
            // bgra, and ffmpeg must be told what is really coming down the pipe.
            var args = BuildArgs(cfg, profileName, effective, outputPath, cap.PixelFormat, audio);
            var proc = new Process { StartInfo = MakePsi(cfg, args), EnableRaisingEvents = true };

            var session = new RecordingSession
            {
                Proc = proc,
                RecordPath = outputPath,
                ProfileName = profileName,
                Target = effective,
                Args = args,
                Wgc = cap,
                Audio = audio,
            };

            // ffmpeg opens its inputs in order and the dshow audio device takes ~1.6s. If we
            // start pumping frames before it is reading, the 64K pipe buffer fills, our own
            // queue fills behind it, and the first second or two of the recording is stale by
            // the time ffmpeg timestamps it.
            //
            // The signal must be "input 0 is open", NOT "Output #". ffmpeg dumps each input's
            // format as soon as that input is opened, but it cannot open input 1 - our pipe -
            // without reading from it, and it does not print "Output #" until every input is
            // open. Waiting for "Output #" is therefore a deadlock: ffmpeg waits for frames we
            // are withholding until it says something it cannot say until we send them. That
            // is what the "did not report an output within 6s" line in the log was.
            var reading = new ManualResetEventSlim(false);
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                session.AppendStderr(e.Data);
                if (!reading.IsSet && e.Data.StartsWith("Input #", StringComparison.Ordinal))
                    reading.Set();
            };
            proc.OutputDataReceived += (_, _) => { };
            if (onExited != null) proc.Exited += onExited;

            // The wait only makes sense when something opens BEFORE the pipe. If the pipe is
            // input 0 - a profile with no audio, or one whose audio device is not installed
            // here and was dropped - ffmpeg cannot print "Input #0" until it has read frames,
            // and waiting for it would be exactly the deadlock described above.
            int firstInput = args.IndexOf("-i");
            if (firstInput >= 0 && firstInput + 1 < args.Count && args[firstInput + 1] == "-")
                reading.Set();

            proc.Start();
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();

            // Off the caller thread: this is the UI thread in tray mode and the wait would
            // freeze the tray for as long as the audio device takes to open.
            Task.Run(() =>
            {
                try
                {
                    if (!reading.Wait(6000))
                        Log.Write("wgc: ffmpeg did not open its first input within 6s; " +
                                  "starting capture anyway");
                    // BaseStream, never the StreamWriter: this pipe carries binary frames and
                    // an encoding-aware writer would corrupt them.
                    cap.Start(proc.StandardInput.BaseStream);
                }
                catch (Exception ex)
                {
                    // Nothing will ever be written, so close the pipe now. Left open, ffmpeg
                    // blocks forever on a rawvideo input that never arrives and has to be
                    // killed at stop, truncating the file for no reason.
                    Log.Write("wgc: could not start capture: " + ex.Message);
                    try { proc.StandardInput.BaseStream.Close(); } catch { }
                }
                finally { reading.Dispose(); }
            });

            return session;
        }
        catch
        {
            audio?.Dispose();
            cap.Dispose();
            throw;
        }
    }

    private static RecordingSession StartDdagrab(Config cfg, string profileName, CaptureTarget t,
                                                 string outputPath, EventHandler? onExited)
    {
        // ffmpeg captures the video itself here, so there is no first frame of ours to start
        // the audio clock on; it starts when ffmpeg opens the pipe instead.
        var audio = OpenAudio(cfg, profileName, zeroOnConnect: true);
        var args = BuildArgs(cfg, profileName, t, outputPath, audio: audio);
        var proc = new Process { StartInfo = MakePsi(cfg, args), EnableRaisingEvents = true };

        var session = new RecordingSession
        {
            Proc = proc,
            RecordPath = outputPath,
            ProfileName = profileName,
            Target = t,
            Args = args,
            Audio = audio,
        };

        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) session.AppendStderr(e.Data); };
        proc.OutputDataReceived += (_, _) => { };

        // Subscribed before Start so a process that dies immediately still reports it.
        if (onExited != null) proc.Exited += onExited;

        try
        {
            proc.Start();
        }
        catch
        {
            audio?.Dispose();
            proc.Dispose();
            throw;
        }
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        return session;
    }

    /// <summary>
    /// Asks ffmpeg to stop by writing "q" to stdin so it flushes the encoder and finalises the
    /// container. Killing is a fallback only, and loses the tail of the recording.
    /// </summary>
    /// <remarks>
    /// Ends the session: the capture and the Process are disposed here, whatever happens, so
    /// only the managed leftovers (StderrTail, Args, paths) may be used afterwards.
    /// </remarks>
    public static bool StopGraceful(RecordingSession s, int timeoutMs = 10000)
    {
        try
        {
            // Audio first, and it may already have stopped: the tray ends it before the stop
            // knock. Its pipe closes once ffmpeg has read what is queued, which with no
            // -shortest is the other half of what lets ffmpeg finish.
            s.Audio?.StopCapture();

            if (s.Wgc != null)
            {
                // stdin is the video pipe here, so "q" would be interpreted as pixels. Stopping
                // the capture and closing the pipe gives ffmpeg EOF, which finalises the file.
                Log.Write(s.Wgc.StatsLine());
                s.Wgc.StopAndClosePipe();

                // StopAndClosePipe closes only a pipe the capture was given. A stop within the
                // first second or so - before the audio device opened and the capture started -
                // finds none, and ffmpeg would wait out the timeout for an EOF nobody sends,
                // then be killed. A capture started after this sees _stopping and does nothing.
                try { s.Proc.StandardInput.BaseStream.Close(); } catch { }
            }
            else
            {
                try
                {
                    s.Proc.StandardInput.Write("q\n");
                    s.Proc.StandardInput.Flush();
                }
                catch
                {
                    // Pipe already gone; fall through to the wait/kill path.
                }
            }

            if (s.Proc.WaitForExit(timeoutMs))
            {
                s.Proc.WaitForExit();   // drain async stderr readers
                return true;
            }

            try { s.Proc.Kill(true); } catch { }
            s.Proc.WaitForExit(3000);
            return false;
        }
        finally
        {
            if (s.Audio != null)
            {
                Log.Write(s.Audio.StatsLine());
                try { s.Audio.Dispose(); } catch { }
            }
            try { s.Wgc?.Dispose(); } catch { }
            // Process handle, three redirected pipes and the exit-wait registration: left to
            // the finalizer, which on an idle tray app may not run for a long time.
            s.Proc.Dispose();
        }
    }

    /// <summary>
    /// Runs a profile for a fraction of a second against a throwaway file, so a typo in the
    /// config is caught on save rather than at the moment you press the hotkey.
    ///
    /// The probe is 1280x720 in the format a real recording would send, for the same reason
    /// the encoder test is (Machine.cs): AMD's RX 9000 encoders refuse small frames. At the
    /// old 320x240 in bgra, a field log showed hevc_amf fail this check with "Init() failed
    /// with error 5" on an RX 9070 XT whose encoder test had just passed at 1280x720, which
    /// left the default profile in a config error on a card that records with it fine.
    /// </summary>
    public static bool DryRun(Config cfg, string profileName, out string log)
    {
        var mon = Monitors.ByIndex(cfg.Capture.Monitor);
        var probe = new CaptureTarget(mon.OutputIndex, new Rectangle(0, 0, 1280, 720), "probe", "probe");
        var tmp = Path.Combine(Path.GetTempPath(),
                               $"{AppInfo.Name}-probe-{Guid.NewGuid():N}.{cfg.Output.RecordExt}");
        // Silence, not the sound card: this checks the argv, and must not fail - or capture
        // whatever is playing - because of the audio device.
        SystemAudio? audio = UsesAudioPipe(cfg.ProfileArgs(profileName)) ? SystemAudio.StartSilence() : null;
        try
        {
            var vars = Placeholders(cfg, probe);
            bool wgc = cfg.BackendFor(profileName) == CaptureBackend.Wgc;
            bool nv12 = wgc && cfg.WantNv12For(profileName);
            if (nv12) vars["pixfmt"] = "nv12";
            var args = new List<string>(GlobalArgs);
            args.AddRange(ExpandProfile(cfg, profileName, vars, audio));
            args.Add("-t");
            args.Add("0.2");
            args.Add(tmp);

            // A WGC profile reads its video from the pipe, so an empty stdin would make the
            // dry run fail with "output file is empty" and condemn a perfectly good profile.
            // Feed it a few black frames of the probe size instead.
            // nv12 is 1.5 bytes a pixel, bgra 4. Twelve frames covers the 0.2 s at 60 fps.
            byte[]? payload = null;
            if (wgc)
            {
                int frame = probe.Local.Width * probe.Local.Height;
                frame = nv12 ? frame * 3 / 2 : frame * 4;
                payload = new byte[frame * 12];
            }

            var (ok, output) = RunToCompletion(cfg, args, 25000, payload);
            log = output;
            return ok;
        }
        catch (Exception ex)
        {
            log = ex.Message;
            return false;
        }
        finally
        {
            audio?.Dispose();
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>
    /// True only if <paramref name="outPath"/> now exists and is not empty. Every caller
    /// deletes the recording on true, so "the command exited 0" is not enough: a blank
    /// finalize, or a custom one that writes somewhere else, would cost the recording.
    /// </summary>
    public static bool RunFinalize(Config cfg, string profileName, string inPath, string outPath,
                                  out string log)
    {
        var template = cfg.FinalizeFor(profileName);
        if (string.IsNullOrWhiteSpace(template))
        {
            log = "finalize is empty for this profile, so there is nothing to deliver; " +
                  "set output.deliver_ext to null to keep the recording as it is";
            return false;
        }

        var vars = new Dictionary<string, string> { ["in"] = inPath, ["out"] = outPath };
        var args = new List<string>(GlobalArgs);
        foreach (var a in Config.Tokenize(template!)) args.Add(Config.Expand(a, vars));

        var (ok, output) = RunToCompletion(cfg, args, 300000);
        log = output;
        if (!ok) return false;

        bool written;
        try { written = File.Exists(outPath) && new FileInfo(outPath).Length > 0; }
        catch { written = false; }
        if (!written)
            log = $"finalize exited cleanly but did not write {outPath}" + Environment.NewLine + output;
        return written;
    }

    public static (bool ok, string log) RunToCompletion(Config cfg, List<string> args, int timeoutMs,
                                                       byte[]? stdinPayload = null)
    {
        using var p = new Process { StartInfo = MakePsi(cfg, args) };
        var sb = new StringBuilder();
        var gate = new object();

        void Capture(string? line)
        {
            if (line == null) return;
            lock (gate) { if (sb.Length < 20000) sb.AppendLine(line); }
        }

        p.ErrorDataReceived += (_, e) => Capture(e.Data);
        p.OutputDataReceived += (_, e) => Capture(e.Data);

        p.Start();
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        try
        {
            if (stdinPayload != null)
                p.StandardInput.BaseStream.Write(stdinPayload, 0, stdinPayload.Length);
        }
        catch { }
        try { p.StandardInput.Close(); } catch { }

        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            lock (gate) return (false, sb + Environment.NewLine + "timed out");
        }
        p.WaitForExit();
        lock (gate) return (p.ExitCode == 0, sb.ToString());
    }

    /// <summary>
    /// Counts the video frames actually in a finished file, by remuxing it to null. This is the
    /// only honest measure of capture rate: the container header always reports the REQUESTED
    /// rate whatever really arrived, which is what hid the frame-rate problem for so long.
    /// Returns -1 if the count could not be read.
    /// </summary>
    public static int CountVideoFrames(Config cfg, string path)
    {
        try
        {
            var args = new List<string>(GlobalArgs)
            {
                "-stats",   // overrides the -nostats in GlobalArgs; the count lives in these lines
                "-i", path, "-map", "0:v:0", "-c", "copy", "-f", "null", "-",
            };
            var (_, log) = RunToCompletion(cfg, args, 120000);

            int frames = -1;
            foreach (var m in FrameCountPattern().Matches(log))
                if (m is System.Text.RegularExpressions.Match mm &&
                    int.TryParse(mm.Groups[1].Value, out var n)) frames = n;
            return frames;
        }
        catch { return -1; }
    }

    public static string ArgsToDisplayString(IEnumerable<string> args) =>
        string.Join(' ', args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));
}
