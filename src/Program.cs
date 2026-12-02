namespace Recorder;

internal static class Program
{
    [STAThread]
    private static int Main(string[] argv)
    {
        var args = argv.ToList();

        string cfgPath = Config.DefaultPath;
        int ci = args.IndexOf("--config");
        if (ci >= 0 && ci + 1 < args.Count)
        {
            cfgPath = args[ci + 1];
            args.RemoveRange(ci, 2);
        }

        // An install from before the rename keeps its state under "recorder". Moved here, before
        // the first log line, because the log lives in the folder being moved - and not while
        // the old exe is still running, whose files are in use and whose config it is watching.
        bool legacyRunning = Mutex.TryOpenExisting(AppInfo.LegacySingletonMutex, out var legacy);
        legacy?.Dispose();
        if (!legacyRunning)
            foreach (var line in AppInfo.MigrateLegacyFiles(cfgPath)) Log.Write("rename: " + line);

        if (args.Any(a => a is "--help" or "-h" or "/?"))
        {
            WithConsole(PrintHelp);
            return 0;
        }

        if (args.Contains("--check"))
        {
            EnsureConfig(cfgPath);
            int rc = 0;
            WithConsole(() => rc = Check(cfgPath));
            return rc;
        }

        if (args.Contains("--download-ffmpeg"))
        {
            int rc = 0;
            WithConsole(() => rc = DownloadFfmpeg());
            return rc;
        }

        if (args.Contains("--windows"))
        {
            EnsureConfig(cfgPath);
            WithConsole(ListWindows);
            return 0;
        }

        int shi = args.IndexOf("--screenshot-monitor");
        if (shi >= 0 || args.Contains("--screenshot-all"))
        {
            int monitor = shi < 0 ? -1
                        : shi + 1 < args.Count && int.TryParse(args[shi + 1], out var m) ? Math.Max(0, m) : 0;
            EnsureConfig(cfgPath);
            int rc = 0;
            WithConsole(() => rc = ScreenshotMonitor(cfgPath, monitor));
            return rc;
        }

        int mi = args.IndexOf("--record-monitor");
        if (mi >= 0)
        {
            int monitor = mi + 1 < args.Count && int.TryParse(args[mi + 1], out var m) ? m : 0;
            int seconds = 5;
            int si = args.IndexOf("--seconds");
            if (si >= 0 && si + 1 < args.Count && int.TryParse(args[si + 1], out var s)) seconds = s;
            // --region x,y,w,h: part of the display, in its own pixels. For testing sizes the
            // whole display never hits, such as the GPU encoders' minimum frame.
            Rectangle? region = null;
            int ri = args.IndexOf("--region");
            if (ri >= 0)
            {
                var parts = ri + 1 < args.Count ? args[ri + 1].Split(',') : [];
                if (parts.Length != 4 || !parts.All(p => int.TryParse(p, out _)))
                {
                    WithConsole(() => Console.WriteLine("--region wants x,y,w,h, like 100,100,320,200"));
                    return 2;
                }
                var v = parts.Select(int.Parse).ToArray();
                region = new Rectangle(v[0], v[1], v[2], v[3]);
            }

            EnsureConfig(cfgPath);
            int rc = 0;
            WithConsole(() => rc = RecordMonitor(cfgPath, monitor, seconds, region));
            return rc;
        }

        // Tray mode. One instance owns the hotkey; a second would silently fail to register it.
        //
        // The singleton check comes BEFORE the config is created, and that order matters. It
        // used to be the other way round, and deleting the config while the tray app was
        // running, then launching it again, did this: the second process wrote a fresh config,
        // hit this check, exited - and the folder prompt, which only fires on the run that
        // created the config, never got its chance. The config was silently back to defaults
        // and the one opportunity to ask had been spent by a process that could not ask.
        using var mutex = new Mutex(true, AppInfo.SingletonMutex, out bool isNew);
        // Restart as administrator starts this copy before the old one has quit: wait for it to
        // let go rather than exiting as a duplicate.
        if (!isNew && args.Contains(AppInfo.RestartedArg))
        {
            try { isNew = mutex.WaitOne(15000); }
            catch (AbandonedMutexException) { isNew = true; }   // it exited holding it: ours now
        }
        if (!isNew || legacyRunning)
        {
            Log.Write(legacyRunning
                ? "the old recorder.exe is still running; quit it from its tray icon first. Exiting"
                : "another instance is already running; exiting");
            Sounds.Error();
            return 1;
        }

        Log.Write($"{AppInfo.Name} {AppInfo.Version} starting" +
                  (ElevationWatch.SelfElevated ? " (as administrator)" : string.Empty));

        var runMoved = Startup.MigrateLegacy();
        if (runMoved != null) Log.Write("rename: " + runMoved);
        if (ElevationWatch.SelfElevated)
        {
            var upgraded = Startup.UpgradeToElevated();
            if (upgraded != null) Log.Write(upgraded);
        }

        bool firstRun = EnsureConfig(cfgPath);

        // Asked once, on the run that created the config, and only in tray mode: the CLI modes
        // are scripted and must never block on a dialog. Everything else about this app is
        // headless, but a recorder that silently writes to a folder you did not choose is worse
        // than one question at install time.
        if (firstRun) AskWhereToSaveRecordings(cfgPath);

        // Every way out says so in the log, so a run that simply ends there - closed from the
        // tray, or killed - is never mistaken for a crash, and a crash is never silent.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Write("CRASHED: " + e.ExceptionObject);

        using (var app = new TrayApp(cfgPath))
            UiLoop.Run();
        Log.Write("exited");
        return 0;
    }

    /// <summary>
    /// Writes the built-in config if there is none, so a bare exe is a complete install.
    /// Returns true if it created one, which is what makes that run the "first run".
    /// </summary>
    private static bool EnsureConfig(string cfgPath)
    {
        bool created = Config.WriteDefaultIfMissing(cfgPath, out var err);
        if (created)
            Log.Write("wrote a default config to " + cfgPath);
        else if (err != null)
            Log.Write("could not write a default config to " + cfgPath + ": " + err);
        return created;
    }

    /// <summary>
    /// First-run folder prompt. Cancelling is a legitimate answer - the embedded default is
    /// %USERPROFILE%/Videos/Recordings, which exists on every Windows install - so this never
    /// blocks startup and never insists.
    /// </summary>
    private static void AskWhereToSaveRecordings(string cfgPath)
    {
        try
        {
            var cfg = Config.Load(cfgPath, out _);
            var current = Environment.ExpandEnvironmentVariables(cfg.Output.Directory);

            var chosen = FolderPicker.Pick(
                "Where should recordings be saved?  (asked once - change it later under " +
                "output.directory in headless-recorder.yaml, or from the tray menu)",
                Directory.Exists(current)
                    ? current
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));

            if (string.IsNullOrWhiteSpace(chosen))
            {
                Log.Write($"first run: kept the default recordings folder ({current})");
                return;
            }

            if (Config.TrySetOutputDirectoryInFile(cfgPath, chosen, out var err))
            {
                try { Directory.CreateDirectory(chosen); } catch { }
                Log.Write("first run: recordings folder set to " + chosen);
            }
            else
            {
                Log.Write("first run: could not save the chosen folder: " + err);
            }
        }
        catch (Exception ex)
        {
            Log.Write("first run: folder prompt failed: " + ex.Message);
        }
    }

    /// <summary>A WinExe has no console of its own, so borrow the caller's for the CLI modes.</summary>
    private static void WithConsole(Action body)
    {
        if (!Win32.AttachConsole(Win32.ATTACH_PARENT_PROCESS)) Win32.AllocConsole();
        try { body(); }
        finally { try { Console.Out.Flush(); } catch { } }
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"headless-recorder {AppInfo.Version}");
        Console.WriteLine("""
            headless-recorder - window, region and display recorder and screenshot tool

              headless-recorder                          run in the tray (default)
              headless-recorder --check                  validate config, list displays, dry-run profiles
              headless-recorder --record-monitor N       record a whole display non-interactively
                                [--seconds S]            duration, default 5
                                [--region x,y,w,h]       only that part of the display
              headless-recorder --screenshot-monitor N   screenshot a whole display to the clipboard
                                                         (and the screenshots folder, if saving is on)
              headless-recorder --screenshot-all         the same, every display on one image
              headless-recorder --download-ffmpeg        fetch FFmpeg from GitHub beside the exe
              headless-recorder --config <path>          use a specific config file
              headless-recorder --help

            In tray mode press the configured hotkey, then either click a window or drag a
            region. Press it again to stop.
            """);
    }

    /// <summary>
    /// Dumps what the selector overlay would offer for hover-highlighting, topmost first.
    /// Bounds come from DWMWA_EXTENDED_FRAME_BOUNDS, so they exclude the invisible resize
    /// border and should match the visible window edges exactly.
    /// </summary>
    private static void ListWindows()
    {
        var windows = WindowList.Snapshot();
        Console.WriteLine($"{windows.Count} candidate windows, topmost first:");
        Console.WriteLine();
        Console.WriteLine($"  {"bounds",-24} {"raw GetWindowRect",-24} title");

        foreach (var w in windows)
        {
            Win32.GetWindowRect(w.Handle, out var raw);
            var r = raw.ToRectangle();
            var b = $"{w.Bounds.Width}x{w.Bounds.Height}+{w.Bounds.X}+{w.Bounds.Y}";
            var rawStr = $"{r.Width}x{r.Height}+{r.X}+{r.Y}";
            var title = w.Title.Length > 60 ? w.Title[..60] + "..." : w.Title;
            Console.WriteLine($"  {b,-24} {rawStr,-24} {(title.Length == 0 ? "(untitled)" : title)}");
        }

        Console.WriteLine();
        Console.WriteLine("A click on any of these records that rectangle; a click on bare desktop");
        Console.WriteLine("records the whole display under the cursor.");
    }

    /// <summary>The tray offers this by itself; the CLI form is for scripting an install.</summary>
    private static int DownloadFfmpeg()
    {
        Console.WriteLine($"downloading FFmpeg ({FfmpegDownload.SizeHint}) to {FfmpegDownload.Destination()}");
        int pct = 0;
        using var bar = DownloadBar.TryShow("Downloading FFmpeg", () => Volatile.Read(ref pct));
        try
        {
            int shown = -1;
            var task = FfmpegDownload.RunAsync(p =>
            {
                Volatile.Write(ref pct, p);
                if (p / 10 == shown) return;
                shown = p / 10;
                Console.WriteLine($"  {p}%");
            });
            // The bar is a window, so its thread has to keep pumping messages while we wait.
            while (!task.Wait(50)) UiLoop.DoEvents();
            Console.WriteLine("installed " + task.GetAwaiter().GetResult());
            return 0;
        }
        catch (Exception ex)
        {
            if (ex is AggregateException { InnerException: { } inner }) ex = inner;
            Console.WriteLine("FAILED: " + ex.Message);
            return 1;
        }
    }

    private static int Check(string cfgPath)
    {
        bool allOk = true;

        Console.WriteLine($"version      : {AppInfo.Version}");
        Console.WriteLine($"config       : {cfgPath}");
        Console.WriteLine($"  exists     : {File.Exists(cfgPath)}");

        var cfg = Config.Load(cfgPath, out var cfgErr);
        if (cfgErr != null)
        {
            Console.WriteLine($"  ERROR      : {cfgErr}");
            allOk = false;
        }
        else
        {
            Console.WriteLine($"  profile    : {cfg.Profile}");
            Console.WriteLine($"  output dir : {Environment.ExpandEnvironmentVariables(cfg.Output.Directory)}");
            Console.WriteLine($"  filename   : {cfg.Output.Filename}");
            Console.WriteLine($"  container  : {cfg.Output.RecordExt} -> {cfg.Output.DeliverExt ?? "(no remux)"}");
            foreach (var (label, name, fallback) in new[]
                     {
                         ("hotkey     ", "capture", Config.DefaultCaptureHotkey),
                         ("screenshot ", "screenshot", Config.DefaultScreenshotHotkey),
                         ("shot all   ", "screenshot_all", Config.DefaultScreenshotAllHotkey),
                         ("shot window", "screenshot_window", Config.DefaultScreenshotWindowHotkey),
                     })
            {
                var hk = cfg.HotkeyFor(name, fallback);
                if (Hotkey.TryParse(hk, out uint hmods, out uint hvk, out var hkErr))
                {
                    Console.WriteLine($"  {label}: {hk}  ->  vk=0x{hvk:X2} ({(Keys)hvk}), mods=0x{hmods:X}");
                }
                else
                {
                    Console.WriteLine($"  {label}: {hk}  ->  INVALID: {hkErr}");
                    allOk = false;
                }
            }
            Console.WriteLine($"  shots      : clipboard" + (cfg.Screenshot.Save
                ? $" + {Environment.ExpandEnvironmentVariables(cfg.ScreenshotDirectory)}"
                : " only"));
        }

        Console.WriteLine();
        var ffmpegExe = FfmpegLocator.Resolve(cfg.FfmpegPath);
        Console.WriteLine($"ffmpeg       : {cfg.FfmpegPath}  ->  {ffmpegExe ?? "NOT FOUND"}");
        if (ffmpegExe == null)
        {
            Console.WriteLine("  " + FfmpegLocator.NotFound(cfg.FfmpegPath).Message);
            Console.WriteLine("  run headless-recorder.exe without arguments to be offered a download, or put");
            Console.WriteLine("  ffmpeg.exe next to headless-recorder.exe");
            Console.WriteLine();
            Console.WriteLine($"log          : {Log.FilePath}");
            Console.WriteLine("RESULT: problems found");
            return 1;
        }
        var (verOk, verLog) = Ffmpeg.RunToCompletion(cfg, new List<string> { "-version" }, 10000);
        var firstLine = verLog.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "(no output)";
        Console.WriteLine($"  {(verOk ? firstLine : "FAILED: " + firstLine)}");
        if (!verOk) allOk = false;

        if (cfgErr == null)
        {
            MachineProbe.Refresh(cfg);
            var encoders = cfg.Profiles.Keys
                .SelectMany(p => MachineProbe.VideoEncoders(cfg.ProfileArgs(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            Console.WriteLine();
            Console.WriteLine("encoders     : (a real test encode, not ffmpeg -encoders)");
            foreach (var e in encoders)
                Console.WriteLine($"  {e,-14} {(MachineProbe.EncoderWorks(e) == true ? "works" : "not available on this PC")}");
            if (Ffmpeg.UsesAudioPipe(cfg.ProfileArgs(cfg.Profile)))
            {
                // Opens the playback device for a moment, exactly as a recording would.
                var audioErr = SystemAudio.Probe(out var audioDesc);
                Console.WriteLine($"audio        : {(audioErr == null ? "system sound, " + audioDesc : $"cannot capture ({audioErr}); recording without sound")}");
            }
            else
            {
                var missingAudio = MachineProbe.MissingAudioDevice(cfg, cfg.Profile);
                Console.WriteLine($"audio        : {(missingAudio == null ? "ok (dshow)" : $"'{missingAudio}' is not installed; recording without sound")}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"wgc          : {(WgcCapture.IsSupported() ? "supported" : "NOT SUPPORTED")}" +
                          $"  (capture.backend = {cfg.Capture.Backend})");

        Console.WriteLine();
        var displays = Monitors.All;   // must enumerate before LastSource is meaningful
        Console.WriteLine($"displays     : via {Monitors.LastSource}");
        foreach (var m in displays)
        {
            Console.WriteLine($"  output_idx {m.OutputIndex}  {m.Bounds.Width}x{m.Bounds.Height} " +
                              $"at {m.Bounds.X},{m.Bounds.Y}  {m.DeviceName}");
        }

        Console.WriteLine();
        Console.WriteLine("profiles     :");
        if (cfgErr == null)
        {
            foreach (var name in cfg.Profiles.Keys)
            {
                string backend;
                try { backend = cfg.BackendFor(name).ToString().ToLowerInvariant(); }
                catch { backend = "?"; }

                Console.Write($"  {name,-14} {backend,-8} ");

                // Every PC lacks some vendor's encoder, so a profile for hardware that is not
                // here is not a problem - unless it is the one selected.
                var missingEncoder = MachineProbe.BrokenEncoder(cfg, name);
                if (missingEncoder != null)
                {
                    bool selected = string.Equals(name, cfg.Profile, StringComparison.Ordinal);
                    Console.WriteLine($"{(selected ? "FAILED" : "n/a")}  (no {missingEncoder} on this PC)");
                    if (selected) allOk = false;
                    continue;
                }

                bool ok;
                string log;
                try { ok = Ffmpeg.DryRun(cfg, name, out log); }
                catch (Exception ex) { ok = false; log = ex.Message; }

                if (ok)
                {
                    Console.WriteLine("OK");
                }
                else
                {
                    allOk = false;
                    Console.WriteLine("FAILED");
                    var reason = log.Split('\n')
                                    .Select(l => l.Trim())
                                    .Where(l => l.Length > 0)
                                    .TakeLast(4);
                    foreach (var l in reason) Console.WriteLine($"                         {l}");
                }
            }

            Console.WriteLine();
            Console.WriteLine($"resolved argv for '{cfg.Profile}' (1920x1080 region on output 0):");
            var probe = new CaptureTarget(0, new Rectangle(0, 0, 1920, 1080), "Example", "region");
            try
            {
                var built = Ffmpeg.BuildArgs(cfg, cfg.Profile, probe, "<output>", forDisplay: true);
                Console.WriteLine("  " + Ffmpeg.ArgsToDisplayString(built));
            }
            catch (Exception ex)
            {
                Console.WriteLine("  ERROR: " + ex.Message);
                allOk = false;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"log          : {Log.FilePath}");
        Console.WriteLine(allOk ? "RESULT: ok" : "RESULT: problems found");
        return allOk ? 0 : 1;
    }

    /// <summary>
    /// The screenshot path without the overlay: capture, PNG, clipboard, file. The clipboard
    /// needs a window to own it, so one is made for the purpose. A negative index is every
    /// display on one image, as the screenshot_all hotkey takes it.
    /// </summary>
    private static int ScreenshotMonitor(string cfgPath, int monitorIndex)
    {
        var cfg = Config.Load(cfgPath, out var err);
        if (err != null) { Console.WriteLine("config error: " + err); return 1; }

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var cursor = cfg.Screenshot.DrawMouse ? CursorSnapshot.Take() : null;
            Shot shot;
            if (monitorIndex < 0)
            {
                shot = Screenshot.GrabAll(Monitors.All.ToList(), out var all);
                cursor?.DrawOnto(shot, all.Location);
            }
            else
            {
                var mon = Monitors.ByIndex(monitorIndex);
                shot = Screenshot.Grab(Screenshot.DisplayTarget(mon, "display" + mon.OutputIndex));
                cursor?.DrawOnto(shot, mon.Bounds.Location);
            }
            long grabMs = sw.ElapsedMilliseconds;
            var png = Png.FromBgra(shot);
            Console.WriteLine($"captured {shot.Width}x{shot.Height} in {grabMs} ms, " +
                              $"PNG {png.Length / 1024} KB in {sw.ElapsedMilliseconds - grabMs} ms");

            using var owner = new MessageWindow();
            Console.WriteLine(ClipboardImage.TrySet(owner.Handle, shot, png, out var clipErr)
                ? "copied to the clipboard"
                : "NOT copied: " + clipErr);

            if (cfg.Screenshot.Save)
            {
                var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(cfg.ScreenshotDirectory));
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd_HHmmss}_cli.png");
                File.WriteAllBytes(path, png);
                Console.WriteLine("saved " + path);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAILED: " + ex.Message);
            return 1;
        }
    }

    private static int RecordMonitor(string cfgPath, int monitorIndex, int seconds, Rectangle? region)
    {
        var cfg = Config.Load(cfgPath, out var err);
        if (err != null)
        {
            Console.WriteLine("config error: " + err);
            return 1;
        }

        var mon = Monitors.ByIndex(monitorIndex);
        var rect = region is { } r ? new Rectangle(mon.Bounds.X + r.X, mon.Bounds.Y + r.Y, r.Width, r.Height)
                                   : mon.Bounds;
        var target = CaptureTarget.FromVirtualRect(rect, "display" + mon.OutputIndex,
                                                   region == null ? "display" : "region", out var gerr);
        if (target == null)
        {
            Console.WriteLine("cannot build capture target: " + gerr);
            return 1;
        }

        // GetFullPath so the CLI spells paths the same way the tray does: the config uses
        // forward slashes, which .NET accepts but Explorer does not.
        var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(cfg.Output.Directory));
        Directory.CreateDirectory(dir);
        var stem = $"{DateTime.Now:yyyy-MM-dd_HHmmss}_cli";
        var recordPath = Path.Combine(dir, stem + "." + cfg.Output.RecordExt.TrimStart('.'));

        Console.WriteLine($"recording output_idx {target.OutputIndex} " +
                          $"{target.Local.Width}x{target.Local.Height} for {seconds}s");
        Console.WriteLine("profile: " + cfg.Profile);

        var session = Ffmpeg.Start(cfg, cfg.Profile, target, recordPath);
        Console.WriteLine("argv: " + Ffmpeg.ArgsToDisplayString(session.Args));

        // The HUD runs here too, which is what makes this mode a real test of it: whatever the
        // overlay draws lands on a screen that this very recording is capturing, so if the
        // exclusion did not work it will be in the output file for anyone to see.
        var hudMon = Monitors.ByIndex(cfg.Capture.Monitor);
        var hud = Hud.TryShow(cfg.Hud, hudMon.Bounds, () =>
        {
            var w = session.Wgc;
            var el = DateTime.UtcNow - session.StartedUtc;
            long mb = 0;
            try { mb = new FileInfo(recordPath).Length / 1048576; } catch { }
            string text = w != null
                ? $@"{cfg.Profile}  {target.Local.Width}x{target.Local.Height}  {el:mm\:ss}  {w.FramesWritten / Math.Max(0.001, el.TotalSeconds):0} fps  {mb} MB"
                : $@"{cfg.Profile}  {target.Local.Width}x{target.Local.Height}  {el:mm\:ss}  {mb} MB";
            if (w != null && w.FramesDropped > 0) text += $"  {w.FramesDropped} DROPPED";
            return new HudState(text, w != null && w.FramesDropped > 0);
        });
        Console.WriteLine("hud: " + (hud != null ? "shown (excluded from capture)" : "not shown"));

        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (session.Proc.HasExited) break;
            UiLoop.DoEvents();   // the HUD is a window; it needs a pumped message loop
            Thread.Sleep(50);
        }

        try { hud?.Dispose(); } catch { }

        if (session.Proc.HasExited)
        {
            Console.WriteLine($"ffmpeg exited early with code {session.Proc.ExitCode}");
            Console.WriteLine(session.StderrTail());
            return 1;
        }

        bool graceful = Ffmpeg.StopGraceful(session);
        Console.WriteLine(graceful ? "stopped gracefully" : "WARNING: had to kill ffmpeg");

        if (!File.Exists(recordPath))
        {
            Console.WriteLine("no output file was produced");
            Console.WriteLine(session.StderrTail());
            return 1;
        }
        Console.WriteLine($"wrote {recordPath} ({new FileInfo(recordPath).Length / 1024.0 / 1024.0:N1} MB)");

        var finalPath = recordPath;
        if (!string.IsNullOrWhiteSpace(cfg.Output.DeliverExt))
        {
            var candidate = Path.ChangeExtension(recordPath, "." + cfg.Output.DeliverExt!.TrimStart('.'));
            if (Ffmpeg.RunFinalize(cfg, cfg.Profile, recordPath, candidate, out var flog))
            {
                finalPath = candidate;
                if (!cfg.Output.KeepRecordFile)
                {
                    try { File.Delete(recordPath); } catch { }
                }
                Console.WriteLine($"remuxed to {finalPath} " +
                                  $"({new FileInfo(finalPath).Length / 1024.0 / 1024.0:N1} MB)");
            }
            else
            {
                Console.WriteLine("finalize failed:");
                Console.WriteLine(flog);
                return 1;
            }
        }

        // A killed ffmpeg can still leave a file that remuxes, missing its tail. This command
        // is the smoke test after a build, so that is a failure, not an ok with a warning.
        if (!graceful)
        {
            Console.WriteLine("RESULT: problems found (ffmpeg had to be killed; the end of the file may be missing)");
            return 1;
        }

        Console.WriteLine("RESULT: ok");
        return 0;
    }
}
