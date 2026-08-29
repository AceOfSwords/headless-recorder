using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;

namespace Recorder;

internal sealed partial class TrayApp : ApplicationContext
{
    /// <summary>Collapses runs of separators left behind by an empty {window}.</summary>
    [GeneratedRegex(@"[_\-\s]{2,}")]
    private static partial Regex SeparatorRunPattern();

    private enum State { Idle, Selecting, Starting, Recording, Stopping }

    private const int HotkeyId = 1;

    private readonly string _cfgPath;
    private readonly MessageForm _msg;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    private readonly Icon _idleIcon;
    private readonly Icon _recIcon;
    private readonly List<IntPtr> _iconHandles = new();

    private FileSystemWatcher? _watcher;
    private Config _cfg;
    private Config? _lastGoodCfg;
    private string? _cfgError;
    private State _state = State.Idle;
    private RecordingSession? _session;
    private string _registeredHotkey = string.Empty;
    private string? _lastOutput;
    private DateTime _lastCfgEvent = DateTime.MinValue;
    private Hud? _hud;

    // CPU is a rate, so it needs a previous sample to subtract from.
    private DateTime _cpuSampledUtc;
    private TimeSpan _cpuLastTotal;
    private double _cpuPercent = -1;

    public TrayApp(string cfgPath)
    {
        _cfgPath = cfgPath;

        _msg = new MessageForm();
        _msg.HotkeyPressed += _ => OnHotkey();

        _cfg = Config.Load(_cfgPath, out _cfgError);

        _idleIcon = MakeIcon(Color.FromArgb(155, 155, 155), solid: false);
        _recIcon = MakeIcon(Color.FromArgb(225, 60, 55), solid: true);

        _tray = new NotifyIcon
        {
            Icon = _idleIcon,
            Visible = true,
            Text = "recorder - idle",
            ContextMenuStrip = BuildMenu(),
        };

        RegisterHotkeyFromConfig();
        SetupWatcher();

        _tick.Tick += (_, _) => { UpdateTooltip(); EnforceRecordingLimits(); };
        _tick.Start();

        if (_cfgError != null)
        {
            Log.Write("config error at startup: " + _cfgError);
            Sounds.Error();
        }
        UpdateTooltip();
        ValidateProfileAsync(chirpOnSuccess: false);
    }

    // ---------- tray plumbing ----------

    private Icon MakeIcon(Color color, bool solid)
    {
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var r = new Rectangle(5, 5, 21, 21);
            if (solid)
            {
                using var b = new SolidBrush(color);
                g.FillEllipse(b, r);
            }
            using var p = new Pen(color, 3.5f);
            g.DrawEllipse(p, r);
        }
        IntPtr h = bmp.GetHicon();
        _iconHandles.Add(h);
        return Icon.FromHandle(h);
    }

    private ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();

        // Grouped by what you are doing, most frequent first: record, then look at what you
        // recorded, then change how it records, then the app itself.
        m.Items.Add("Capture / stop", null, (_, _) => OnHotkey());
        m.Items.Add(new ToolStripSeparator());

        m.Items.Add("Open recordings folder", null, (_, _) => OpenOutputFolder());
        m.Items.Add(new ToolStripSeparator());

        var profiles = new ToolStripMenuItem("Profile");
        m.Items.Add(profiles);
        var folder = new ToolStripMenuItem("Recordings folder...", null, (_, _) => ChangeOutputFolder());
        m.Items.Add(folder);
        m.Items.Add("Edit config file", null, (_, _) => ShellOpen(_cfgPath));
        m.Items.Add("Reload config", null, (_, _) => ReloadConfig());
        m.Items.Add(new ToolStripSeparator());

        var startup = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup());
        m.Items.Add(startup);
        m.Items.Add("Show log", null, (_, _) => ShellOpen(Log.FilePath));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Quit", null, (_, _) => Quit());

        m.Opening += (_, _) =>
        {
            m.Items[0].Text = _state == State.Recording ? "Stop recording" : "Capture";
            m.Items[0].Enabled = _state is State.Idle or State.Recording;

            // Rebuilt each time it opens: the config is hot-reloaded, so the profile list can
            // change under us between one right-click and the next.
            profiles.DropDownItems.Clear();
            foreach (var name in _cfg.Profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                var backend = _cfg.BackendFor(name).ToString().ToLowerInvariant();
                var item = new ToolStripMenuItem($"{name}  ({backend})", null,
                                                 (_, _) => SwitchProfile(name))
                {
                    Checked = string.Equals(name, _cfg.Profile, StringComparison.Ordinal),
                    // Switching mid-recording would apply to the NEXT recording anyway, which
                    // reads as a no-op and invites a second click. Say no instead.
                    Enabled = _state == State.Idle,
                };
                profiles.DropDownItems.Add(item);
            }
            profiles.Text = $"Profile: {_cfg.Profile}";

            // The path is what you actually want to see here, not the word "folder".
            var dir = Environment.ExpandEnvironmentVariables(_cfg.Output.Directory);
            folder.Text = "Recordings folder: " + Shorten(dir, 44);
            folder.Enabled = _state == State.Idle;

            startup.Checked = Startup.IsEnabled();
        };
        return m;
    }

    /// <summary>
    /// Writes the choice back to recorder.yaml rather than holding it in memory, so it survives
    /// a restart and stays the single source of truth. The file watcher picks the edit up and
    /// reloads, which also re-runs profile validation - the same path as editing it by hand.
    /// </summary>
    private void SwitchProfile(string name)
    {
        if (string.Equals(name, _cfg.Profile, StringComparison.Ordinal)) return;

        if (!Config.TrySetProfileInFile(_cfgPath, name, out var err))
        {
            Log.Write($"could not switch to profile '{name}': {err}");
            Sounds.Error();
            Notify("Could not switch profile", err ?? "unknown error");
            return;
        }
        Log.Write($"profile switched to '{name}' from the tray");
    }

    /// <summary>Middle of a long path is what matters least; keep both ends.</summary>
    private static string Shorten(string path, int max)
    {
        if (path.Length <= max) return path;
        int tail = (max - 3) * 2 / 3;
        int head = max - 3 - tail;
        return path[..head] + "..." + path[^tail..];
    }

    /// <summary>
    /// Same dialog as the first run, available whenever. Writes straight to the config file so
    /// there is one source of truth, and the watcher reloads it like any other edit.
    /// </summary>
    private void ChangeOutputFolder()
    {
        if (_state != State.Idle) return;

        try
        {
            var current = Environment.ExpandEnvironmentVariables(_cfg.Output.Directory);
            using var dlg = new FolderBrowserDialog
            {
                Description = "Where should recordings be saved?",
                UseDescriptionForTitle = true,
                SelectedPath = Directory.Exists(current)
                    ? current
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                ShowNewFolderButton = true,
            };
            if (dlg.ShowDialog() != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
                return;

            if (Config.TrySetOutputDirectoryInFile(_cfgPath, dlg.SelectedPath, out var err))
            {
                try { Directory.CreateDirectory(dlg.SelectedPath); } catch { }
                Log.Write("recordings folder set to " + dlg.SelectedPath);
            }
            else
            {
                Log.Write("could not change the recordings folder: " + err);
                Sounds.Error();
                Notify("Could not change folder", err ?? "unknown error");
            }
        }
        catch (Exception ex)
        {
            Log.Write("folder dialog failed: " + ex.Message);
        }
    }

    private void ToggleStartup()
    {
        bool wanted = !Startup.IsEnabled();
        if (!Startup.TrySet(wanted, out var err))
        {
            Log.Write($"could not {(wanted ? "enable" : "disable")} start with Windows: {err}");
            Sounds.Error();
            Notify("Start with Windows", err ?? "unknown error");
            return;
        }
        Log.Write("start with Windows: " + (wanted ? "enabled" : "disabled"));
        if (wanted)
            Notify("Start with Windows",
                   "Enabled. Note that a task started this way is not elevated, so the hotkey " +
                   "will not fire while an elevated window has focus - use Task Scheduler with " +
                   "highest privileges if you need that.");
    }

    private void UpdateTooltip()
    {
        string text = _state switch
        {
            State.Recording when _session != null =>
                $"recorder - recording {DateTime.UtcNow - _session.StartedUtc:hh\\:mm\\:ss}",
            State.Stopping => "recorder - finalising",
            State.Selecting => "recorder - selecting",
            _ => _cfgError != null ? "recorder - CONFIG ERROR" : "recorder - idle",
        };
        if (text.Length > 63) text = text[..63];
        _tray.Text = text;
    }

    private void Notify(string title, string message)
    {
        try { _tray.ShowBalloonTip(6000, title, message, ToolTipIcon.Warning); } catch { }
    }

    private static void ShellOpen(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write($"could not open {path}: {ex.Message}"); }
    }

    private void OpenOutputFolder()
    {
        try
        {
            // GetFullPath, always. The config carries forward slashes - "D:/Recordings" - which
            // are fine everywhere in .NET and fine in ffmpeg, but Explorer is not .NET: given
            // "/select,\"D:/Recordings\clip.mp4\"" it parses as far as the drive and opens D:            // instead, with no error. GetFullPath is what turns that into a real Windows path.
            if (_lastOutput != null && File.Exists(_lastOutput))
            {
                Process.Start("explorer.exe", $"/select,\"{Path.GetFullPath(_lastOutput)}\"");
                return;
            }
            var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_cfg.Output.Directory));
            Directory.CreateDirectory(dir);
            ShellOpen(dir);
        }
        catch (Exception ex) { Log.Write("open folder failed: " + ex.Message); }
    }

    // ---------- hotkey ----------

    private void RegisterHotkeyFromConfig()
    {
        _cfg.Hotkeys.TryGetValue("capture", out var combo);
        if (string.IsNullOrWhiteSpace(combo)) combo = "Ctrl+Shift+F9";
        if (combo == _registeredHotkey) return;

        if (_registeredHotkey.Length > 0)
        {
            Win32.UnregisterHotKey(_msg.Handle, HotkeyId);
            _registeredHotkey = string.Empty;
        }

        if (!Hotkey.TryParse(combo, out uint mods, out uint vk, out var err))
        {
            Log.Write($"hotkey '{combo}' invalid: {err}");
            Sounds.Error();
            return;
        }
        if (!Win32.RegisterHotKey(_msg.Handle, HotkeyId, mods, vk))
        {
            Log.Write($"hotkey '{combo}' could not be registered - already taken by another app?");
            Sounds.Error();
            return;
        }
        _registeredHotkey = combo;
        Log.Write($"hotkey registered: {combo} (vk=0x{vk:X2}, mods=0x{mods:X})");
    }

    private void OnHotkey()
    {
        switch (_state)
        {
            case State.Idle: BeginSelection(); break;
            case State.Recording: BeginStop(); break;
            default: break;   // selecting / starting / stopping: ignore
        }
    }

    // ---------- selection ----------

    private void BeginSelection()
    {
        if (_cfgError != null)
        {
            Sounds.Error();
            Notify("Config error", _cfgError);
            return;
        }

        _state = State.Selecting;
        UpdateTooltip();
        try
        {
            var windows = WindowList.Snapshot();
            using var overlay = new SelectorOverlay(_cfg, windows);
            overlay.ShowDialog();

            if (overlay.Result.Cancelled)
            {
                _state = State.Idle;
                UpdateTooltip();
                return;
            }
            StartRecording(overlay.Result);
        }
        catch (Exception ex)
        {
            Log.Write("selection failed: " + ex);
            Sounds.Error();
            _state = State.Idle;
            UpdateTooltip();
        }
    }

    // ---------- recording ----------

    private void StartRecording(SelectorResult r)
    {
        var target = CaptureTarget.FromVirtualRect(r.VirtualRect, r.WindowTitle, r.Mode,
                                                  out var geomErr, r.Hwnd);
        if (target == null)
        {
            Log.Write("selection rejected: " + geomErr);
            Sounds.Error();
            Notify("Cannot record", geomErr ?? "invalid selection");
            _state = State.Idle;
            UpdateTooltip();
            return;
        }

        string path;
        try
        {
            path = ResolveOutputPath(target);
        }
        catch (Exception ex)
        {
            Log.Write("could not resolve output path: " + ex.Message);
            Sounds.Error();
            Notify("Cannot record", ex.Message);
            _state = State.Idle;
            UpdateTooltip();
            return;
        }

        double minFree = _cfg.Output.MinFreeGb;
        if (minFree > 0)
        {
            double free = FreeGbOn(_cfg.Output.Directory);
            if (free >= 0 && free < minFree)
            {
                var msg = $"only {free:0.0} GB free, need {minFree:0.0} GB";
                Log.Write("refusing to start: " + msg);
                Sounds.Error();
                Notify("Cannot record", msg);
                _state = State.Idle;
                UpdateTooltip();
                return;
            }
        }

        _state = State.Starting;
        try
        {
            _session = Ffmpeg.Start(_cfg, _cfg.Profile, target, path, (_, _) => OnFfmpegExited());

            // Close the game mid-recording and frames simply stop arriving: ffmpeg sits on a
            // pipe that will never carry another frame while the tray still says "recording".
            // Finish the file instead.
            if (_session.Wgc != null)
                _session.Wgc.TargetClosed += () =>
                {
                    if (_msg.IsDisposed) return;
                    try { _msg.BeginInvoke(new Action(() => AutoStop("the captured window closed"))); }
                    catch { }
                };

            _state = State.Recording;
            _tray.Icon = _recIcon;
            Sounds.Start();

            var session = _session;
            _cpuSampledUtc = default; _cpuPercent = -1;
            _hud = Hud.TryShow(_cfg.Hud, r.VirtualRect, () => DescribeProgress(session));

            var t2 = _session.Target;
            Log.Write($"start {t2.Mode} {t2.Local.Width}x{t2.Local.Height} " +
                      $"at {t2.Local.X},{t2.Local.Y} output_idx={t2.OutputIndex} " +
                      $"backend={_cfg.BackendFor(_cfg.Profile).ToString().ToLowerInvariant()} " +
                      $"profile={_cfg.Profile} -> {path}");
        }
        catch (Exception ex)
        {
            Log.Write("ffmpeg failed to start: " + ex.Message);
            Sounds.Error();
            Notify("Cannot start ffmpeg", ex.Message);
            _session = null;
            _state = State.Idle;
        }
        UpdateTooltip();
    }

    private void OnFfmpegExited()
    {
        if (_msg.IsDisposed) return;
        try { _msg.BeginInvoke(new Action(HandleUnexpectedExit)); } catch { }
    }

    /// <summary>
    /// Covers both a failed startup and a mid-recording crash: either way ffmpeg exited while
    /// we still believed we were recording.
    /// </summary>
    private void HandleUnexpectedExit()
    {
        if (_state != State.Recording) return;   // expected exit, BeginStop is handling it

        var s = _session;
        _session = null;
        _state = State.Idle;
        _tray.Icon = _idleIcon;
        Sounds.Error();

        if (s != null)
        {
            // The capture is ours, not ffmpeg's, and nothing else will ever shut it down: left
            // alone it keeps converting and copying frames into a dead pipe, holding the D3D
            // device and its threads, until the process exits.
            try { s.Wgc?.StopAndClosePipe(); } catch { }
            try { s.Wgc?.Dispose(); } catch { }
            CloseHud();

            int code = -1;
            try { code = s.Proc.ExitCode; } catch { }
            Log.Write($"ffmpeg exited unexpectedly with code {code}");
            Log.Write("args: " + Ffmpeg.ArgsToDisplayString(s.Args));
            Log.Write("stderr tail:" + Environment.NewLine + s.StderrTail());
            Notify("Recording failed", "ffmpeg exited unexpectedly. See log for details.");
        }
        UpdateTooltip();
    }

    /// <summary>
    /// Ends a recording for a reason other than the hotkey - the target closed, the drive is
    /// filling, the time limit was reached. Same path as a manual stop, so the file is
    /// finalised identically; the only difference is that it says why.
    /// </summary>
    private void CloseHud()
    {
        var h = _hud;
        _hud = null;
        if (h == null) return;
        try { h.Close(); h.Dispose(); } catch { }
    }

    /// <summary>
    /// One line for the overlay. On the WGC backend the dropped count is authoritative and is
    /// worth shouting about: it is the difference between a recording that is merely running
    /// and one that is losing frames, which is invisible until you play the file back.
    /// </summary>
    private HudState DescribeProgress(RecordingSession? s)
    {
        if (s == null) return new HudState("--:--", false);

        var elapsed = DateTime.UtcNow - s.StartedUtc;
        string time = elapsed.ToString(elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");

        // Size comes off the container being written, not from counting bytes ourselves: it is
        // what actually landed on disk, muxer overhead and all, and it is the number that says
        // whether the chosen profile is the one you wanted while you can still stop.
        string size = "0 MB";
        try
        {
            var fi = new FileInfo(s.RecordPath);
            if (fi.Exists)
                size = fi.Length >= 1073741824
                    ? $"{fi.Length / 1073741824.0:0.0} GB"
                    : $"{fi.Length / 1048576.0:0} MB";
        }
        catch { }

        var w = s.Wgc;
        double secs = Math.Max(0.001, elapsed.TotalSeconds);

        // One line, ordered by how often you look at it: what is running, what it is capturing,
        // how long, how well, how big, what it costs. The resolution is the only visible
        // confirmation that capture.scale and the window selection gave the frame size meant.
        string res = $"{s.Target.Local.Width}x{s.Target.Local.Height}";
        string cpu = SampleCpuPercent(s) is var p && p >= 0 ? $"cpu {p:0}%" : "cpu --";

        string text = w != null
            ? $"{s.ProfileName}  {res}  {time}  {w.FramesWritten / secs:0} fps  {size}  {cpu}"
            : $"{s.ProfileName}  {res}  {time}  {size}  {cpu}";

        long dropped = w?.FramesDropped ?? 0;
        if (dropped > 0) text += $"  {dropped} DROPPED";

        return new HudState(text, dropped > 0);
    }

    /// <summary>
    /// Share of the whole machine's CPU spent recording: ffmpeg plus this process, because the
    /// WGC backend does the frame copy here rather than in ffmpeg and reporting only ffmpeg
    /// would understate it. 100% would mean every core saturated.
    ///
    /// Returns -1 until there are two samples to subtract, since CPU time is a counter, not a
    /// level - a single reading says how much has been used ever, which is not the question.
    /// </summary>
    private double SampleCpuPercent(RecordingSession s)
    {
        try
        {
            var now = DateTime.UtcNow;
            var total = Process.GetCurrentProcess().TotalProcessorTime;
            try { if (!s.Proc.HasExited) total += s.Proc.TotalProcessorTime; } catch { }

            if (_cpuSampledUtc != default)
            {
                double wall = (now - _cpuSampledUtc).TotalSeconds;
                if (wall >= 0.2)
                {
                    double used = (total - _cpuLastTotal).TotalSeconds;
                    _cpuPercent = Math.Clamp(100.0 * used / (wall * Environment.ProcessorCount), 0, 100);
                    _cpuSampledUtc = now;
                    _cpuLastTotal = total;
                }
            }
            else
            {
                _cpuSampledUtc = now;
                _cpuLastTotal = total;
            }
        }
        catch { }
        return _cpuPercent;
    }

    private void AutoStop(string reason)
    {
        if (_state != State.Recording) return;
        Log.Write("stopping automatically: " + reason);
        Notify("Recording stopped", reason);
        BeginStop();
    }

    /// <summary>
    /// Free space on the output drive, or -1 if it cannot be determined (a UNC path, say),
    /// in which case the caller must not treat it as "full".
    /// </summary>
    private static double FreeGbOn(string directory)
    {
        try
        {
            var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory));
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return -1;
            var d = new DriveInfo(root);
            return d.IsReady ? d.AvailableFreeSpace / 1073741824.0 : -1;
        }
        catch { return -1; }
    }

    /// <summary>
    /// Runs once a second alongside the tooltip. Both limits exist because the files are large
    /// - roughly 20 GB an hour at the default profile - so a forgotten recording, or one that
    /// outlives the free space, is a real way to lose the drive rather than a hypothetical one.
    /// </summary>
    private void EnforceRecordingLimits()
    {
        if (_state != State.Recording || _session == null) return;

        int maxMinutes = _cfg.Output.MaxMinutes;
        if (maxMinutes > 0 &&
            (DateTime.UtcNow - _session.StartedUtc).TotalMinutes >= maxMinutes)
        {
            AutoStop($"reached the {maxMinutes} minute limit");
            return;
        }

        double minFree = _cfg.Output.MinFreeGb;
        if (minFree > 0)
        {
            double free = FreeGbOn(_cfg.Output.Directory);
            if (free >= 0 && free < minFree)
                AutoStop($"only {free:0.0} GB free on the output drive");
        }
    }

    private void BeginStop()
    {
        var s = _session;
        if (s == null)
        {
            _state = State.Idle;
            UpdateTooltip();
            return;
        }

        _session = null;
        _state = State.Stopping;
        _tray.Icon = _idleIcon;
        CloseHud();
        UpdateTooltip();

        // Acknowledge the keypress NOW. Everything below - flushing the encoder, remuxing,
        // counting frames - happens after capture has already ended, and used to run before
        // any feedback at all, so a stop that had in fact worked instantly felt like a stop
        // that had been ignored. FinishStop still reports failures.
        Sounds.Stop();

        var cfg = _cfg;
        Task.Run(() =>
        {
            // Still synchronous: StopGraceful has to wait on ffmpeg flushing its encoder, and
            // the whole point of this Task is that the UI thread does not. Making it async
            // would move the wait, not remove it, and every caller here is already off-thread.
            bool graceful = Ffmpeg.StopGraceful(s);
            string finalPath = s.RecordPath;
            bool remuxOk = true;
            string log = string.Empty;

            if (!string.IsNullOrWhiteSpace(cfg.Output.DeliverExt) && File.Exists(s.RecordPath))
            {
                var candidate = Path.ChangeExtension(s.RecordPath,
                                                     "." + cfg.Output.DeliverExt!.TrimStart('.'));
                remuxOk = Ffmpeg.RunFinalize(cfg, s.ProfileName, s.RecordPath, candidate, out log);
                if (remuxOk)
                {
                    finalPath = candidate;
                    if (!cfg.Output.KeepRecordFile)
                    {
                        try { File.Delete(s.RecordPath); } catch { }
                    }
                }
            }

            ReportRealFrameRate(cfg, s, finalPath);

            try
            {
                _msg.BeginInvoke(new Action(() => FinishStop(graceful, remuxOk, finalPath, log)));
            }
            catch { }
        });
    }

    /// <summary>
    /// Logs how many frames actually landed. The container header always claims the requested
    /// rate whatever really arrived, so without this the only way to notice a degraded capture
    /// is to watch the file and feel the stutter.
    /// </summary>
    private static void ReportRealFrameRate(Config cfg, RecordingSession s, string finalPath)
    {
        try
        {
            double secs = (DateTime.UtcNow - s.StartedUtc).TotalSeconds;
            if (secs < 0.5 || !File.Exists(finalPath)) return;

            int frames = Ffmpeg.CountVideoFrames(cfg, finalPath);
            Log.Write(frames < 0
                ? $"frame count unavailable ({secs:F1}s recorded)"
                : $"real rate: {frames} frames in {secs:F1}s = {frames / secs:F1} fps " +
                  $"(requested {cfg.Capture.Fps})");
        }
        catch (Exception ex) { Log.Write("frame-rate report failed: " + ex.Message); }
    }

    private void FinishStop(bool graceful, bool remuxOk, string finalPath, string log)
    {
        _state = State.Idle;
        _tray.Icon = _idleIcon;
        _lastOutput = finalPath;

        if (!graceful)
            Log.Write("ffmpeg did not exit gracefully within the timeout and was killed; " +
                      "the tail of the recording may be missing");

        if (!remuxOk)
        {
            Log.Write("finalize failed, keeping the recording container:" + Environment.NewLine + log);
            Sounds.Error();
            Notify("Saved without remux", Path.GetFileName(finalPath));
        }
        // The success beep already played in BeginStop, when the key was pressed.

        Log.Write("saved " + finalPath);
        UpdateTooltip();
    }

    private string ResolveOutputPath(CaptureTarget t)
    {
        var now = DateTime.Now;
        var vars = new Dictionary<string, string>
        {
            ["date"] = now.ToString("yyyy-MM-dd"),
            ["time"] = now.ToString("HHmmss"),
            ["mode"] = t.Mode,
            ["window"] = Config.SanitizeForFilename(t.WindowTitle),
            ["w"] = t.Local.Width.ToString(),
            ["h"] = t.Local.Height.ToString(),
            ["monitor"] = t.OutputIndex.ToString(),
        };

        var name = Config.Expand(_cfg.Output.Filename, vars);

        // An empty {window} would otherwise leave a dangling separator.
        name = SeparatorRunPattern().Replace(name, "_").Trim('_', '-', ' ');
        if (name.Length == 0) name = now.ToString("yyyy-MM-dd_HHmmss");

        // Normalised here so every path that leaves this method is a real Windows path, and
        // the log, the HUD and Explorer all agree on how it is spelled.
        var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_cfg.Output.Directory));
        Directory.CreateDirectory(dir);

        var ext = "." + _cfg.Output.RecordExt.TrimStart('.');
        var path = Path.Combine(dir, name + ext);
        for (int n = 2; File.Exists(path); n++)
            path = Path.Combine(dir, $"{name}-{n}{ext}");
        return path;
    }

    // ---------- config reload ----------

    private void SetupWatcher()
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_cfgPath))!;
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(_cfgPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += OnCfgChanged;
            _watcher.Created += OnCfgChanged;
            _watcher.Renamed += OnCfgChanged;
        }
        catch (Exception ex)
        {
            Log.Write("config watcher could not start: " + ex.Message);
        }
    }

    private void OnCfgChanged(object sender, FileSystemEventArgs e)
    {
        // Editors emit several events per save.
        var now = DateTime.UtcNow;
        if ((now - _lastCfgEvent).TotalMilliseconds < 300) return;
        _lastCfgEvent = now;

        if (_msg.IsDisposed) return;
        try { _msg.BeginInvoke(new Action(ReloadConfig)); } catch { }
    }

    private void ReloadConfig()
    {
        var fresh = Config.Load(_cfgPath, out var err);
        if (err != null)
        {
            _cfgError = err;
            Log.Write("config rejected, keeping previous: " + err);
            Sounds.Error();
            UpdateTooltip();
            return;
        }

        _cfg = fresh;
        _cfgError = null;
        RegisterHotkeyFromConfig();
        UpdateTooltip();
        ValidateProfileAsync(chirpOnSuccess: true);
    }

    /// <summary>
    /// Runs the selected profile for a fraction of a second so a broken edit is caught now
    /// rather than when the hotkey is next pressed. Skipped while recording, because the dry
    /// run would open the same audio device.
    /// </summary>
    private void ValidateProfileAsync(bool chirpOnSuccess)
    {
        if (_state != State.Idle) return;

        var candidate = _cfg;
        var previous = _lastGoodCfg;

        Task.Run(() =>
        {
            bool ok;
            string log;
            try { ok = Ffmpeg.DryRun(candidate, candidate.Profile, out log); }
            catch (Exception ex) { ok = false; log = ex.Message; }

            if (_msg.IsDisposed) return;
            try
            {
                _msg.BeginInvoke(new Action(() =>
                {
                    if (ok)
                    {
                        _lastGoodCfg = candidate;
                        _cfgError = null;
                        if (chirpOnSuccess) Sounds.ConfigOk();
                    }
                    else
                    {
                        Log.Write($"profile '{candidate.Profile}' failed validation:" +
                                  Environment.NewLine + log);
                        _cfgError = $"profile '{candidate.Profile}' failed validation";
                        if (previous != null && !ReferenceEquals(previous, _cfg))
                        {
                            _cfg = previous;
                            _cfgError = null;
                            Log.Write("reverted to the last working config");
                            RegisterHotkeyFromConfig();
                        }
                        Sounds.Error();
                    }
                    UpdateTooltip();
                }));
            }
            catch { }
        });
    }

    // ---------- shutdown ----------

    private void Quit()
    {
        // Never leave a half-written container behind.
        if (_state == State.Recording && _session != null)
        {
            var s = _session;
            _session = null;
            _state = State.Stopping;
            Log.Write("quit requested while recording; stopping gracefully first");

            CloseHud();
            Ffmpeg.StopGraceful(s);
            if (!string.IsNullOrWhiteSpace(_cfg.Output.DeliverExt) && File.Exists(s.RecordPath))
            {
                var candidate = Path.ChangeExtension(s.RecordPath,
                                                     "." + _cfg.Output.DeliverExt!.TrimStart('.'));
                if (Ffmpeg.RunFinalize(_cfg, s.ProfileName, s.RecordPath, candidate, out _)
                    && !_cfg.Output.KeepRecordFile)
                {
                    try { File.Delete(s.RecordPath); } catch { }
                }
                Log.Write("saved " + candidate);
            }
        }
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                if (_registeredHotkey.Length > 0) Win32.UnregisterHotKey(_msg.Handle, HotkeyId);
            }
            catch { }

            CloseHud();
            _tick.Stop();
            _tick.Dispose();
            _watcher?.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _msg.Dispose();

            foreach (var h in _iconHandles)
            {
                try { Win32.DestroyIcon(h); } catch { }
            }
        }
        base.Dispose(disposing);
    }
}
