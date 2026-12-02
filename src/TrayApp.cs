using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Recorder;

internal sealed partial class TrayApp : IDisposable
{
    /// <summary>Collapses runs of separators left behind by an empty {window}.</summary>
    [GeneratedRegex(@"[_\-\s]{2,}")]
    private static partial Regex SeparatorRunPattern();

    private enum State { Idle, Selecting, Starting, Recording, Stopping }

    private const int HotkeyId = 1, ScreenshotHotkeyId = 2, ScreenshotAllHotkeyId = 3,
                      ScreenshotWindowHotkeyId = 4;
    // Record monitor 1, 2, 3 (left to right) are ids 11, 12, 13.
    private const int RecordMonitorHotkeyBase = 10, RecordMonitorHotkeys = 3;

    /// <summary>How long the tray menu's clicked item takes to fade out (SPI_SELECTIONFADE).</summary>
    private const int MenuFadeMs = 350;

    private readonly string _cfgPath;
    private readonly MessageWindow _msg;
    private readonly TrayIcon _tray;
    private readonly IntPtr _idleIcon;
    private readonly IntPtr _recIcon;

    private FileSystemWatcher? _watcher;
    private Config _cfg;
    private Config? _lastGoodCfg;
    private string? _cfgError;
    private State _state = State.Idle;
    private RecordingSession? _session;
    private string _registeredHotkey = string.Empty;
    private string _registeredShotHotkey = string.Empty;
    private string _registeredShotAllHotkey = string.Empty;
    private string _registeredShotWindowHotkey = string.Empty;
    // A screenshot hotkey shot (no selector) still being captured or saved.
    private bool _instantShotBusy;
    private readonly string[] _registeredMonitorHotkeys = [string.Empty, string.Empty, string.Empty];
    private string? _lastScreenshot;
    private string? _lastOutput;
    private DateTime _lastCfgEvent = DateTime.MinValue;
    private Hud? _hud;
    private ElevationWatch? _elevationWatch;
    private readonly HotkeyPoller _poller;
    // When Windows last delivered each hotkey, to tell a blocked press from a normal one.
    private readonly Dictionary<int, long> _lastDelivered = new();

    // Setup state for a PC that is not the one this was built on - see CheckSetup.
    private bool _ffmpegMissing;
    private bool _offerOpen;
    private bool _downloading;
    private volatile int _downloadPct;
    private DownloadBar? _downloadBar;
    private bool _profileFallbackTried;
    private bool _audioWarned;
    private bool _audioInstalling;

    // CPU is a rate, so it needs a previous sample to subtract from.
    private DateTime _cpuSampledUtc;
    private TimeSpan _cpuLastTotal;
    private double _cpuPercent = -1;

    public TrayApp(string cfgPath)
    {
        _cfgPath = cfgPath;

        _msg = new MessageWindow();
        _msg.HotkeyPressed += id =>
        {
            _lastDelivered[id] = Environment.TickCount64;
            DispatchHotkey(id);
        };
        _msg.Message += OnTrayMessage;
        _elevationWatch = ElevationWatch.Start();
        // Created before the hotkeys are registered, which hand it their combinations.
        _poller = new HotkeyPoller((id, downAt) =>
            Task.Delay(HotkeyPoller.SettleMs).ContinueWith(_ =>
            {
                if (!_msg.IsDisposed) _msg.Post(() => OnPolledHotkey(id, downAt));
            }, TaskScheduler.Default));

        _cfg = Config.Load(_cfgPath, out _cfgError);

        _idleIcon = Icons.MakeCircle(155, 155, 155, solid: false);
        _recIcon = Icons.MakeCircle(225, 60, 55, solid: true);

        _tray = new TrayIcon(_msg.Handle, _idleIcon, "headless-recorder - idle");

        RegisterHotkeyFromConfig();
        SetupWatcher();

        _msg.Tick += () => { UpdateTooltip(); EnforceRecordingLimits(); };
        _msg.StartTick(1000);

        if (_cfgError != null)
        {
            Log.Write("config error at startup: " + _cfgError);
            Sounds.Error();
        }
        UpdateTooltip();
        CheckSetup(chirpOnSuccess: false);
    }

    // ---------- tray plumbing ----------

    /// <summary>
    /// The tray icon reports clicks as plain mouse messages on the owner window, so the menu is
    /// built fresh on every right-click rather than being a live object we mutate. That is
    /// simpler than it sounds and it fixes a real problem for free: the config is hot-reloaded,
    /// so the profile list can change between one right-click and the next.
    /// </summary>
    private void OnTrayMessage(uint msg, IntPtr w, IntPtr l)
    {
        if (msg != TrayIcon.CallbackMessage) return;

        // Either button opens the menu. Left-click deliberately does NOT start a capture: a
        // stray click on a tray icon should never begin recording your screen.
        uint mouse = (uint)(l.ToInt64() & 0xFFFF);
        if (mouse is Native.WM_RBUTTONUP or Native.WM_LBUTTONUP) ShowMenu();
    }

    private void ShowMenu()
    {
        // A tray click can be dispatched by the open menu's own loop. A thread gets one menu at
        // a time, so the nested one would fail - and on its way out clear IsOpen while the
        // outer menu is still up, which RunSelector relies on.
        if (MenuBuilder.IsOpen) return;

        using var menu = new MenuBuilder();
        bool idle = _state == State.Idle;

        // Four groups, most frequent first: do something, look at what was made, change how
        // it is made, the app itself. Recordings and screenshots are laid out the same way in
        // each group, so the one you are not looking for is never in the way of the other.

        // ---- do something ----
        if (_cfgError != null)
            menu.Item("Config error - show log", () => ShellOpen(Log.FilePath));

        string recordLabel = _state == State.Recording && _session != null
            ? $"Stop recording  ({DateTime.UtcNow - _session.StartedUtc:h\\:mm\\:ss})"
            : "Record video";
        menu.Item(recordLabel + Shortcut(_registeredHotkey), OnHotkey,
                  enabled: idle || _state == State.Recording);
        // Delayed because the screen is frozen the moment the selector opens, and Windows is
        // still fading the clicked item out for a few hundred ms after the menu returns; a
        // region taken from the frozen copy would have that ghost in it.
        menu.Item("Take screenshot" + Shortcut(_registeredShotHotkey),
                  () => Task.Delay(MenuFadeMs).ContinueWith(_ => _msg.Post(OnScreenshotHotkey),
                                                            TaskScheduler.Default),
                  enabled: idle);

        if (_ffmpegMissing)
            menu.Item(_downloading ? $"Downloading FFmpeg... {_downloadPct}%" : "Download FFmpeg...",
                      OfferFfmpegDownload, enabled: !_downloading);
        else if (_audioInstalling || MachineProbe.MissingAudioDevice(_cfg, _cfg.Profile) != null)
            menu.Item(_audioInstalling ? "Installing sound add-on..." : "Install sound add-on...",
                      () => OfferAudioAddon(askedByUser: true),
                      enabled: !_audioInstalling && idle);
        menu.Separator();

        // ---- look at what was made ----
        menu.Item("Open recordings folder", OpenOutputFolder);
        // Screenshots go to the clipboard unless saving is on; until then there is no folder
        // worth opening, and an item that opens an empty one only looks broken.
        if (_cfg.Screenshot.Save)
            menu.Item("Open screenshots folder", OpenScreenshotFolder);
        menu.Separator();

        // ---- change how it is made ----
        // Changing things mid-recording would apply to the NEXT recording, which reads as a
        // no-op and invites a second click. Greyed out says no instead.
        var rec = menu.Submenu("Recording settings");
        rec.Info("Saved in " + FolderLabel(_cfg.Output.Directory));
        rec.Item("Change folder...", ChangeOutputFolder, enabled: idle);
        rec.Separator();
        rec.Item("Show cursor", () => ToggleCursor("capture", _cfg.Capture.DrawMouse, "recordings"),
                 enabled: idle, isChecked: _cfg.Capture.DrawMouse);
        rec.Separator();
        rec.Info("Profile");
        foreach (var name in _cfg.Profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            var backend = _cfg.BackendFor(name).ToString().ToLowerInvariant();
            var broken = MachineProbe.BrokenEncoder(_cfg, name);
            var label = broken == null ? $"{name}  ({backend})" : $"{name}  (no {broken} on this PC)";
            rec.Item(MenuBuilder.Literal(label), () => SwitchProfile(name),
                     enabled: idle && broken == null, radio: true,
                     isChecked: string.Equals(name, _cfg.Profile, StringComparison.Ordinal));
        }

        var shots = menu.Submenu("Screenshot settings");
        bool ownShotFolder = !string.IsNullOrWhiteSpace(_cfg.Screenshot.Directory);
        shots.Info(!_cfg.Screenshot.Save ? "Copied to the clipboard only"
                   : ownShotFolder ? "Copied, and saved in " + FolderLabel(_cfg.ScreenshotDirectory)
                   : "Copied, and saved with the recordings");
        shots.Item("Change folder...", ChangeScreenshotFolder, enabled: idle);
        if (ownShotFolder)
            shots.Item("Use the recordings folder", () => SetScreenshotFolder(null), enabled: idle);
        shots.Separator();
        shots.Item("Show cursor", () => ToggleCursor("screenshot", _cfg.Screenshot.DrawMouse, "screenshots"),
                   isChecked: _cfg.Screenshot.DrawMouse);
        shots.Item("Also save to the folder", ToggleScreenshotSave, isChecked: _cfg.Screenshot.Save);
        menu.Separator();

        // ---- the app itself ----
        menu.Item(Startup.IsElevated ? "Start with Windows (as administrator)" : "Start with Windows",
                  ToggleStartup, isChecked: Startup.IsEnabled());
        // For a game that runs as administrator, which no normal program's hotkey can reach.
        if (!ElevationWatch.SelfElevated)
            menu.Item("Restart as administrator", RestartElevated, enabled: idle);
        menu.Item("Edit config file", () => ShellOpen(_cfgPath));
        // Edits are picked up by the file watcher; this is only for when it could not start.
        if (_watcher == null)
            menu.Item("Reload config", ReloadConfig);
        menu.Item("Show log", () => ShellOpen(Log.FilePath));
        menu.Separator();
        menu.Item("Quit", () => { Log.Write("quit from the tray menu"); Quit(); });

        menu.Show(_msg.Handle);
    }

    /// <summary>Right-aligned after a tab, the way menus show a shortcut. Empty if none is registered.</summary>
    private static string Shortcut(string hotkey) =>
        hotkey.Length == 0 ? string.Empty : "\t" + MenuBuilder.Literal(hotkey);

    /// <summary>The path is what you actually want to see, not the word "folder".</summary>
    private static string FolderLabel(string dir) =>
        MenuBuilder.Literal(Shorten(Environment.ExpandEnvironmentVariables(dir), 44));

    /// <summary>
    /// Writes the choice back to the config file rather than holding it in memory, so it survives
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
            var chosen = FolderPicker.Pick(
                "Where should recordings be saved?",
                Directory.Exists(current)
                    ? current
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                _msg.Handle);
            if (string.IsNullOrWhiteSpace(chosen)) return;

            if (Config.TrySetOutputDirectoryInFile(_cfgPath, chosen, out var err))
            {
                try { Directory.CreateDirectory(chosen); } catch { }
                Log.Write("recordings folder set to " + chosen);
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
        // No balloon on success, like every other toggle: the checkmark is the confirmation. It
        // used to explain the elevation caveat here, behind a warning icon, in more text than a
        // balloon shows; that caveat lives in the README's troubleshooting section instead.
        Log.Write("start with Windows: " + (wanted ? "enabled" : "disabled") +
                  (wanted ? " (not elevated: the hotkey will not reach elevated windows)" : ""));
    }

    private void UpdateTooltip()
    {
        string text = _state switch
        {
            State.Recording when _session != null =>
                $"headless-recorder - recording {DateTime.UtcNow - _session.StartedUtc:hh\\:mm\\:ss}",
            State.Stopping => "headless-recorder - finalising",
            State.Selecting => "headless-recorder - selecting",
            _ when _downloading => $"headless-recorder - downloading FFmpeg {_downloadPct}%",
            _ when _ffmpegMissing => "headless-recorder - FFmpeg missing",
            _ => _cfgError != null ? "headless-recorder - CONFIG ERROR" : "headless-recorder - idle",
        };
        if (text.Length > 63) text = text[..63];
        _tray.SetTip(text);
    }

    private void Notify(string title, string message)
    {
        try { _tray.Balloon(title, message); } catch { }
    }

    /// <summary>Setup news: no warning icon, no sound. Nothing here is an emergency.</summary>
    private void NotifyQuiet(string title, string message)
    {
        try { _tray.Balloon(title, message, quiet: true); } catch { }
    }

    private static void ShellOpen(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            return;
        }
        catch (Exception ex) when (File.Exists(path))
        {
            // Plenty of PCs have no handler for .yaml, or one left behind by an uninstalled
            // editor, which fails as "The system cannot find the file specified". Every
            // Windows has Notepad, and both the config and the log are plain text.
            Log.Write($"could not open {path} with its associated program ({ex.Message}); using Notepad");
        }
        catch (Exception ex)
        {
            Log.Write($"could not open {path}: {ex.Message}");
            return;
        }

        try { Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path } })?.Dispose(); }
        catch (Exception ex) { Log.Write($"could not open {path} in Notepad: {ex.Message}"); }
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
                Process.Start("explorer.exe", $"/select,\"{Path.GetFullPath(_lastOutput)}\"")?.Dispose();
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
        RegisterHotkey(HotkeyId, _cfg.HotkeyFor("capture", Config.DefaultCaptureHotkey),
                       ref _registeredHotkey);
        RegisterHotkey(ScreenshotHotkeyId, _cfg.HotkeyFor("screenshot", Config.DefaultScreenshotHotkey),
                       ref _registeredShotHotkey);
        RegisterHotkey(ScreenshotAllHotkeyId, _cfg.HotkeyFor("screenshot_all", Config.DefaultScreenshotAllHotkey),
                       ref _registeredShotAllHotkey);
        RegisterHotkey(ScreenshotWindowHotkeyId,
                       _cfg.HotkeyFor("screenshot_window", Config.DefaultScreenshotWindowHotkey),
                       ref _registeredShotWindowHotkey);
        for (int n = 1; n <= RecordMonitorHotkeys; n++)
            RegisterHotkey(RecordMonitorHotkeyBase + n, _cfg.HotkeyFor($"record_monitor_{n}", $"Ctrl+Shift+{6 + n}"),
                           ref _registeredMonitorHotkeys[n - 1]);
    }

    private void RegisterHotkey(int id, string combo, ref string registered)
    {
        if (combo == registered) return;

        if (registered.Length > 0)
        {
            Win32.UnregisterHotKey(_msg.Handle, id);
            _poller.Remove(id);
            registered = string.Empty;
        }

        if (!Hotkey.TryParse(combo, out uint mods, out uint vk, out var err))
        {
            Log.Write($"hotkey '{combo}' invalid: {err}");
            Sounds.Error();
            return;
        }
        if (!Win32.RegisterHotKey(_msg.Handle, id, mods, vk))
        {
            Log.Write($"hotkey '{combo}' could not be registered - already taken by another app?");
            Sounds.Error();
            return;
        }
        registered = combo;
        _poller.Set(id, mods, vk);
        Log.Write($"hotkey registered: {combo} (vk=0x{vk:X2}, mods=0x{mods:X})");
    }

    private void DispatchHotkey(int id)
    {
        if (id == ScreenshotHotkeyId) OnScreenshotHotkey();
        else if (id == ScreenshotAllHotkeyId) OnInstantScreenshot(window: false);
        else if (id == ScreenshotWindowHotkeyId) OnInstantScreenshot(window: true);
        else if (id > RecordMonitorHotkeyBase && id <= RecordMonitorHotkeyBase + RecordMonitorHotkeys)
            OnRecordMonitorHotkey(id - RecordMonitorHotkeyBase);
        else OnHotkey();
    }

    /// <summary>
    /// A combination the poller saw go down. If Windows delivered the hotkey around the same
    /// moment, this is the same press seen twice and is dropped; if not, the focused program
    /// blocked it, and it is acted on here instead.
    /// </summary>
    private void OnPolledHotkey(int id, long downAt)
    {
        if (_lastDelivered.TryGetValue(id, out var delivered) && Math.Abs(delivered - downAt) < 500)
            return;
        var fg = Win32.GetForegroundWindow();
        Log.Write($"hotkey id {id} arrived only through polling: the focused window " +
                  $"('{(fg == IntPtr.Zero ? "" : Win32.GetWindowTitle(fg))}') blocks hotkeys. Acting on it.");
        DispatchHotkey(id);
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

    /// <summary>
    /// The record-monitor hotkeys: the whole of monitor <paramref name="n"/> at once, with no
    /// selector. The selector is a window that takes the focus, and taking the focus from a
    /// game in exclusive fullscreen drops it to the desktop - so for those, this is the way to
    /// start. Pressed again, or the capture hotkey, stops it as usual. Monitors are numbered
    /// as <see cref="MonitorsInHotkeyOrder"/> says. A number past the last monitor takes the
    /// last one, so the hotkeys never do nothing.
    /// </summary>
    private void OnRecordMonitorHotkey(int n)
    {
        switch (_state)
        {
            case State.Idle:
                if (!ReadyToRecord()) return;
                Monitors.Refresh();   // plugged in or out since the last press
                var ordered = MonitorsInHotkeyOrder();
                if (ordered.Count == 0)
                {
                    Log.Write("record monitor: no monitors found");
                    Sounds.Error();
                    return;
                }
                int pick = Math.Min(n, ordered.Count);
                var mon = ordered[pick - 1];
                Log.Write($"record monitor {n}: " + (pick == n ? "" : $"only {ordered.Count}, so monitor {pick}: ") +
                          Describe(mon) + ". In hotkey order: " +
                          string.Join("; ", ordered.Select((m, i) => $"{i + 1} = {Describe(m)}")));

                // A fullscreen window on that monitor - the game - gets no readout on top of it,
                // and names the file, which would otherwise carry no title at all.
                var fg = Win32.GetForegroundWindow();
                bool fullscreenThere = fg != IntPtr.Zero && fg != Win32.GetShellWindow() &&
                                       WindowList.GetVisibleBounds(fg).Contains(mon.Bounds);

                _state = State.Starting;
                UpdateTooltip();
                StartRecording(new SelectorResult
                {
                    Cancelled = false, Mode = "display", VirtualRect = mon.Bounds, NoHud = fullscreenThere,
                    WindowTitle = fullscreenThere ? Win32.GetWindowTitle(fg) : string.Empty,
                });
                break;
            case State.Recording: BeginStop(); break;
            default: break;
        }
    }

    /// <summary>
    /// The main display first, then the rest left to right (top to bottom where stacked).
    /// Pure left to right was tried first and got a common desk wrong: a portrait screen to the
    /// left of the main one became monitor 1. Windows' own display numbers would be the ideal,
    /// but they are not reliably readable; the main display is, it is Display 1 on most PCs,
    /// and it is the one a game runs on. The main display is the one at the desktop origin.
    /// </summary>
    private static List<MonitorTarget> MonitorsInHotkeyOrder() =>
        Monitors.All.OrderBy(m => m.Bounds.X == 0 && m.Bounds.Y == 0 ? 0 : 1)
                    .ThenBy(m => m.Bounds.X).ThenBy(m => m.Bounds.Y).ToList();

    private static string Describe(MonitorTarget m) =>
        $"{m.DeviceName} {m.Bounds.Width}x{m.Bounds.Height} at {m.Bounds.X},{m.Bounds.Y}" +
        (m.Bounds.X == 0 && m.Bounds.Y == 0 ? " (main)" : "");

    // ---------- selection ----------

    /// <summary>
    /// What both ways of starting a recording check first. Without ffmpeg there is nothing to
    /// record WITH, and finding that out after the selection overlay has been and gone is the
    /// worst moment to.
    /// </summary>
    private bool ReadyToRecord()
    {
        if (FfmpegLocator.Resolve(_cfg.FfmpegPath) == null)
        {
            _ffmpegMissing = true;
            UpdateTooltip();
            OfferFfmpegDownload();
            return false;
        }
        if (_ffmpegMissing)
        {
            // Put in place by hand since it was found missing; catch up on the encoder and
            // audio checks that could not run without it.
            CheckSetup(chirpOnSuccess: false);
        }

        if (_cfgError != null)
        {
            Sounds.Error();
            Notify("Config error", _cfgError);
            return false;
        }
        return true;
    }

    private void BeginSelection()
    {
        if (!ReadyToRecord()) return;

        _state = State.Selecting;
        UpdateTooltip();
        RunSelector((r, _) => StartRecording(r), "selection", quiet: false);
    }

    /// <summary>
    /// Freezes the screen and lists the windows straight away, while a menu the user wants
    /// is still open, then shows the selector - after the recorder's own tray menu has closed,
    /// if the hotkey arrived while it was up. <paramref name="onPicked"/> runs on the UI
    /// thread for a selection that was not cancelled, and must be done with the frozen screen
    /// before it returns.
    /// </summary>
    private void RunSelector(Action<SelectorResult, FrozenScreen> onPicked, string what, bool quiet)
    {
        void Fail(Exception ex)
        {
            Log.Write($"{what} failed: {ex}");
            if (!quiet) Sounds.Error();
            _state = State.Idle;
            UpdateTooltip();
        }

        FrozenScreen? frozenOrNull = null;
        List<WindowInfo> windows;
        try
        {
            // The cached HMONITORs die when a display sleeps, is replugged or changes mode;
            // WGC then rejects them with E_INVALIDARG for the rest of the session. Selections
            // are rare enough to re-enumerate every time.
            Monitors.Refresh();
            frozenOrNull = new FrozenScreen();
            windows = WindowList.Snapshot();
        }
        catch (Exception ex)
        {
            // A whole-desktop bitmap with no finalizer: dropped here, it would never be freed.
            frozenOrNull?.Dispose();
            Fail(ex);
            return;
        }
        var frozen = frozenOrNull;

        void Show()
        {
            try
            {
                SelectorResult r;
                using (var overlay = new SelectorOverlay(_cfg, windows, frozen))
                {
                    overlay.ShowModal();
                    r = overlay.Result;
                }
                if (r.Cancelled)
                {
                    _state = State.Idle;
                    UpdateTooltip();
                    return;
                }
                onPicked(r, frozen);
            }
            catch (Exception ex) { Fail(ex); }
            finally { frozen.Dispose(); }
        }

        if (MenuBuilder.IsOpen) MenuBuilder.CloseThen(Show);
        else Show();
    }

    // ---------- screenshots ----------

    /// <summary>
    /// Same selection as recording; the capture, encoding and saving run off the UI thread,
    /// and only the clipboard - which belongs to the UI thread's window - comes back to it.
    ///
    /// Ignored while recording, on purpose: the selection overlay would be in the video.
    ///
    /// No sound ever, and no notification unless something failed: a screenshot is often
    /// taken mid-conversation or mid-game, and the image turning up on the clipboard is all
    /// the confirmation that is wanted.
    /// </summary>
    private void OnScreenshotHotkey()
    {
        if (_state != State.Idle)
        {
            if (_state == State.Recording)
                Log.Write("screenshot ignored: recording, and the selection overlay would be in the video");
            return;
        }

        _state = State.Selecting;
        UpdateTooltip();
        RunSelector(TakeScreenshot, "screenshot selection", quiet: true);
    }

    private void TakeScreenshot(SelectorResult r, FrozenScreen frozen)
    {
        var target = CaptureTarget.FromVirtualRect(r.VirtualRect, r.WindowTitle, r.Mode,
                                                  out var geomErr, r.Hwnd);
        if (target == null)
        {
            Log.Write("screenshot selection rejected: " + geomErr);
            NotifyQuiet("Cannot take screenshot", geomErr ?? "invalid selection");
            _state = State.Idle;
            UpdateTooltip();
            return;
        }

        _state = State.Starting;   // ignores both hotkeys until this one is finished
        UpdateTooltip();
        bool drawCursor = _cfg.Screenshot.DrawMouse;

        // What the selector showed is what is taken: the screen as it was when the hotkey was
        // pressed. It used to be captured live once the selector closed, which took whatever
        // was on screen a moment AFTER the click - another window, if the user had already
        // Alt+Tabbed away - and by then every open menu had closed too.
        //
        // A window is the exception, still captured live through WGC: that sees the window
        // itself even where something else covers it, so switching away does not matter.
        if (target.Mode == "window" && target.Hwnd != IntPtr.Zero)
        {
            var cursor = drawCursor ? frozen.DetachCursor() : null;
            DeliverScreenshot(target, () =>
            {
                using (cursor)
                {
                    var shot = Screenshot.Grab(target);
                    if (cursor != null) cursor.DrawOnto(shot, WindowList.GetVisibleBounds(target.Hwnd).Location);
                    return shot;
                }
            }, () => { _state = State.Idle; UpdateTooltip(); });
            return;
        }

        Shot frozenShot;
        Point origin;
        try
        {
            var mon = Monitors.ByIndex(target.OutputIndex).Bounds;
            // A display is cropped whole: target.Local is rounded to even sizes for video.
            var rect = target.Mode == "display"
                ? mon
                : target.Local with { X = mon.X + target.Local.X, Y = mon.Y + target.Local.Y };
            frozenShot = frozen.Crop(rect);
            origin = Rectangle.Intersect(rect, frozen.Bounds).Location;
            if (drawCursor) frozen.Cursor?.DrawOnto(frozenShot, origin);
        }
        catch (Exception ex)
        {
            Log.Write("screenshot failed: " + ex);
            NotifyQuiet("Screenshot failed", ex.Message);
            _state = State.Idle;
            UpdateTooltip();
            return;
        }
        DeliverScreenshot(target, () => frozenShot, () => { _state = State.Idle; UpdateTooltip(); });
    }

    /// <summary>
    /// The screenshot hotkeys that need no selector: every display at once, or the focused
    /// window. Taken the moment the key goes down, through WGC, so a game is captured as it is
    /// rather than through a selector that would take its focus.
    ///
    /// Unlike the selector these also work while recording: nothing appears on screen, so
    /// nothing can end up in the video.
    /// </summary>
    private void OnInstantScreenshot(bool window)
    {
        string what = window ? "window screenshot" : "screenshot of all displays";
        if (_state is not (State.Idle or State.Recording))
        {
            Log.Write($"{what} ignored: busy ({_state})");
            return;
        }
        if (_instantShotBusy)
        {
            Log.Write($"{what} ignored: the previous one is still being saved");
            return;
        }

        var cursor = _cfg.Screenshot.DrawMouse ? CursorSnapshot.Take() : null;
        IntPtr fg = window ? Win32.GetForegroundWindow() : IntPtr.Zero;
        if (window && !IsScreenshotWindow(fg))
        {
            Log.Write($"{what}: no window has the focus " +
                      $"('{(fg == IntPtr.Zero ? "" : Win32.GetClassName(fg))}'), so all displays instead");
            window = false;
        }

        CaptureTarget target;
        Func<Shot> grab;
        try
        {
            if (window)
            {
                var bounds = WindowList.GetVisibleBounds(fg);
                target = new CaptureTarget(Monitors.ForRect(bounds).OutputIndex,
                                           new Rectangle(0, 0, bounds.Width, bounds.Height),
                                           Win32.GetWindowTitle(fg), "window", fg);
                grab = () =>
                {
                    var shot = Screenshot.Grab(target);
                    cursor?.DrawOnto(shot, WindowList.GetVisibleBounds(fg).Location);
                    return shot;
                };
            }
            else
            {
                // Not refreshed mid-recording: re-enumerating then has nothing to gain, and a
                // recording has enough on its plate. Idle, it catches a display replugged since.
                if (_state == State.Idle) Monitors.Refresh();
                var monitors = Monitors.All.ToList();
                var all = monitors.Count == 0 ? Rectangle.Empty
                        : monitors.Select(m => m.Bounds).Aggregate(Rectangle.Union);
                target = new CaptureTarget(0, new Rectangle(0, 0, all.Width, all.Height), string.Empty, "all");
                grab = () =>
                {
                    var shot = Screenshot.GrabAll(monitors, out var at);
                    cursor?.DrawOnto(shot, at.Location);
                    return shot;
                };
            }
        }
        catch (Exception ex)
        {
            cursor?.Dispose();
            Log.Write($"{what} failed: {ex}");
            NotifyQuiet("Screenshot failed", ex.Message);
            return;
        }

        _instantShotBusy = true;
        DeliverScreenshot(target, () => { using (cursor) return grab(); }, () => _instantShotBusy = false);
    }

    /// <summary>
    /// A window worth a window screenshot: not the desktop, the taskbar or one of our own,
    /// all of which are what has the focus when nothing else does.
    /// </summary>
    private static bool IsScreenshotWindow(IntPtr h)
    {
        if (h == IntPtr.Zero || h == Win32.GetShellWindow() || h == Win32.GetDesktopWindow()) return false;
        if (Win32.GetWindowThreadProcessId(h, out uint pid) == 0 || pid == (uint)Environment.ProcessId)
            return false;
        return Win32.GetClassName(h) is not ("Progman" or "WorkerW" or "Shell_TrayWnd"
                                             or "Shell_SecondaryTrayWnd");
    }

    /// <summary>
    /// The second half of every screenshot: <paramref name="grab"/>, the PNG and the file run
    /// off the UI thread, and the clipboard - which belongs to the UI thread's window - back on
    /// it, after <paramref name="done"/>. <paramref name="target"/> names the file and the log line.
    /// </summary>
    private void DeliverScreenshot(CaptureTarget target, Func<Shot> grab, Action done)
    {
        var cfg = _cfg;
        Task.Run(() =>
        {
            Shot? shot = null;
            byte[]? png = null;
            string? saved = null;
            Exception? error = null;
            try
            {
                shot = grab();
                png = Png.FromBgra(shot);
                if (cfg.Screenshot.Save)
                {
                    saved = BuildOutputPath(cfg.ScreenshotDirectory, cfg.Screenshot.Filename, "png", target);
                    File.WriteAllBytes(saved, png);
                }
            }
            catch (Exception ex) { error = ex; }

            if (_msg.IsDisposed) return;
            _msg.Post(() =>
            {
                done();

                if (error != null || shot == null || png == null)
                {
                    Log.Write("screenshot failed: " + error);
                    NotifyQuiet("Screenshot failed", error?.Message ?? "no image");
                    return;
                }

                bool copied = ClipboardImage.TrySet(_msg.Handle, shot, png, out var clipErr);
                if (saved != null) _lastScreenshot = saved;
                Log.Write($"screenshot {target.Mode} {shot.Width}x{shot.Height}" +
                          (copied ? " copied" : " NOT copied: " + clipErr) +
                          (saved != null ? " and saved to " + saved : string.Empty));

                // Success says nothing at all; only a failure is worth interrupting for. A
                // clipboard failure counts even when the file was saved, since the clipboard
                // is where the user will go looking for it.
                if (!copied)
                    NotifyQuiet(saved != null ? "Screenshot saved, but not copied" : "Screenshot not copied",
                                (clipErr ?? "the clipboard refused it") +
                                (saved != null ? ". Saved as " + Path.GetFileName(saved) : string.Empty));
            });
        });
    }

    private void ToggleScreenshotSave()
    {
        bool next = !_cfg.Screenshot.Save;
        if (Config.TrySetInFile(_cfgPath, "screenshot", "save", next ? "true" : "false", out var err))
            Log.Write("screenshots: save to folder " + (next ? "on" : "off"));
        else
            NotifyQuiet("Could not change the setting", err ?? "unknown error");
        // The file watcher reloads the config, as for every other change from the menu.
    }

    /// <summary>Flips draw_mouse under capture: or screenshot:, which are separate on purpose.</summary>
    private void ToggleCursor(string section, bool current, string what)
    {
        bool next = !current;
        if (Config.TrySetInFile(_cfgPath, section, "draw_mouse", next ? "true" : "false", out var err))
            Log.Write($"{what}: cursor " + (next ? "shown" : "hidden"));
        else
            NotifyQuiet("Could not change the setting", err ?? "unknown error");
        // The file watcher reloads the config, as for every other change from the menu.
    }

    private void ChangeScreenshotFolder()
    {
        if (_state != State.Idle) return;
        try
        {
            var current = Environment.ExpandEnvironmentVariables(_cfg.ScreenshotDirectory);
            var chosen = FolderPicker.Pick(
                "Where should screenshots be saved?",
                Directory.Exists(current)
                    ? current
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                _msg.Handle);
            if (string.IsNullOrWhiteSpace(chosen)) return;

            // Picking the recordings folder itself means "with the recordings": stored as the
            // empty default, so it keeps following if the recordings folder moves later.
            var recordings = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_cfg.Output.Directory));
            bool same = string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen)),
                                      Path.TrimEndingDirectorySeparator(recordings),
                                      StringComparison.OrdinalIgnoreCase);
            SetScreenshotFolder(same ? null : chosen);
        }
        catch (Exception ex)
        {
            Log.Write("folder dialog failed: " + ex.Message);
        }
    }

    /// <summary>Null puts screenshots back with the recordings. The watcher reloads the file.</summary>
    private void SetScreenshotFolder(string? folder)
    {
        var value = folder == null ? "\"\"" : $"\"{folder.Replace('\\', '/')}\"";
        if (Config.TrySetInFile(_cfgPath, "screenshot", "directory", value, out var err))
        {
            if (folder != null) { try { Directory.CreateDirectory(folder); } catch { } }
            Log.Write("screenshots folder set to " + (folder ?? "the recordings folder"));
        }
        else
        {
            NotifyQuiet("Could not change folder", err ?? "unknown error");
        }
    }

    private void OpenScreenshotFolder()
    {
        try
        {
            if (_lastScreenshot != null && File.Exists(_lastScreenshot))
            {
                Process.Start("explorer.exe", $"/select,\"{Path.GetFullPath(_lastScreenshot)}\"")?.Dispose();
                return;
            }
            var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_cfg.ScreenshotDirectory));
            Directory.CreateDirectory(dir);
            ShellOpen(dir);
        }
        catch (Exception ex)
        {
            Log.Write("could not open the screenshots folder: " + ex.Message);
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

        // The start knock plays BEFORE ffmpeg opens the audio device, and capture waits for it
        // to finish. Played after, as it used to be, it landed in the first tenth of a second of
        // every recording with sound: measured at -34 to -37 dB in the 880 Hz band, against a
        // noise floor of about -65, and it is gone at the floor with this order. The device
        // keeps nothing from before it opens, so finishing first is enough. The wait is safe:
        // the hotkey is ignored while Starting, and 0.3s right after a click is not felt.
        Sounds.Start();
        Thread.Sleep(Sounds.StartDurationMs);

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
                    _msg.Post(() => AutoStop("the captured window closed"));
                };

            _state = State.Recording;
            _tray.SetIcon(_recIcon);

            var session = _session;
            _cpuSampledUtc = default; _cpuPercent = -1;
            _hud = r.NoHud ? null : Hud.TryShow(_cfg.Hud, r.VirtualRect, () => DescribeProgress(session));
            if (r.NoHud) Log.Write("hud: not shown over a fullscreen window (started without the selector)");

            var t2 = _session.Target;
            Log.Write($"start {t2.Mode} {t2.Local.Width}x{t2.Local.Height} " +
                      $"at {t2.Local.X},{t2.Local.Y} output_idx={t2.OutputIndex} " +
                      $"backend={_cfg.BackendFor(_cfg.Profile).ToString().ToLowerInvariant()} " +
                      $"profile={_cfg.Profile} -> {path}");
        }
        catch (FfmpegNotFoundException ex)
        {
            // Deleted or moved since the check in BeginSelection.
            Log.Write(ex.Message);
            _session = null;
            _state = State.Idle;
            _ffmpegMissing = true;
            UpdateTooltip();
            OfferFfmpegDownload();
            return;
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
        _msg.Post(HandleUnexpectedExit);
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
        _tray.SetIcon(_idleIcon);
        Sounds.Error();

        if (s != null)
        {
            // The capture is ours, not ffmpeg's, and nothing else will ever shut it down: left
            // alone it keeps converting and copying frames into a dead pipe, holding the D3D
            // device and its threads, until the process exits.
            try { s.Wgc?.StopAndClosePipe(); } catch { }
            try { s.Wgc?.Dispose(); } catch { }
            try { s.Audio?.Dispose(); } catch { }
            CloseHud();

            int code = -1;
            try
            {
                s.Proc.WaitForExit();   // it has exited; this drains the async stderr readers
                code = s.Proc.ExitCode;
            }
            catch { }
            Log.Write($"ffmpeg exited unexpectedly with code {code}");
            Log.Write("args: " + Ffmpeg.ArgsToDisplayString(s.Args));
            Log.Write("stderr tail:" + Environment.NewLine + s.StderrTail());
            s.Proc.Dispose();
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
        try { h.Dispose(); } catch { }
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
            // Environment.CpuUsage, not Process.GetCurrentProcess(): that allocates a Process
            // and opens a handle on every call, which here is every HUD repaint.
            var total = Environment.CpuUsage.TotalTime;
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
    /// - roughly 20 GB an hour at the wgc profile - so a forgotten recording, or one that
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
        _tray.SetIcon(_idleIcon);
        CloseHud();
        UpdateTooltip();

        // Acknowledge the keypress NOW. Everything below - flushing the encoder, remuxing,
        // counting frames - happens after capture has already ended, and used to run before
        // any feedback at all, so a stop that had in fact worked instantly felt like a stop
        // that had been ignored. FinishStop still reports failures.
        //
        // System audio ends first, so the knock is not in the recording. It takes a few ms:
        // the capture thread fills the timeline to this moment and stops. (A dshow profile
        // keeps capturing until ffmpeg stops, so there the knock can still reach the tail.)
        s.Audio?.StopCapture();
        Sounds.Stop();

        var cfg = _cfg;
        // Taken here, when the key was pressed: the rate below is about the capture, and the
        // encoder flush and the remux that follow would otherwise count as recording time.
        var stoppedUtc = DateTime.UtcNow;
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

            ReportRealFrameRate(cfg, s, finalPath, stoppedUtc);

            _msg.Post(() => FinishStop(graceful, remuxOk, finalPath, log));
        });
    }

    /// <summary>
    /// Logs how many frames actually landed. The container header always claims the requested
    /// rate whatever really arrived, so without this the only way to notice a degraded capture
    /// is to watch the file and feel the stutter.
    /// </summary>
    private static void ReportRealFrameRate(Config cfg, RecordingSession s, string finalPath,
                                            DateTime stoppedUtc)
    {
        try
        {
            double secs = (stoppedUtc - s.StartedUtc).TotalSeconds;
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
        _tray.SetIcon(_idleIcon);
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

    private string ResolveOutputPath(CaptureTarget t) =>
        BuildOutputPath(_cfg.Output.Directory, _cfg.Output.Filename, _cfg.Output.RecordExt, t);

    /// <summary>
    /// A fresh, normalised path from a filename template. Never an existing file: a clash -
    /// two screenshots in one second, say - gets a -2, -3 suffix.
    /// </summary>
    private static string BuildOutputPath(string directory, string template, string extension,
                                          CaptureTarget t)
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

        var name = Config.Expand(template, vars);

        // An empty {window} would otherwise leave a dangling separator.
        name = SeparatorRunPattern().Replace(name, "_").Trim('_', '-', ' ');
        if (name.Length == 0) name = now.ToString("yyyy-MM-dd_HHmmss");

        // Normalised here so every path that leaves this method is a real Windows path, and
        // the log, the HUD and Explorer all agree on how it is spelled.
        var dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory));
        Directory.CreateDirectory(dir);

        var ext = "." + extension.TrimStart('.');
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
        _msg.Post(ReloadConfig);
    }

    private void ReloadConfig() => ReloadConfig(chirpOnSuccess: true);

    private void ReloadConfig(bool chirpOnSuccess)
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
        CheckSetup(chirpOnSuccess);
    }

    // ---------- setup on someone else's PC ----------

    /// <summary>
    /// Everything this PC must have before the selected profile can work, in dependency
    /// order: ffmpeg, then the encoders and audio device the profiles name, then the dry run.
    /// Runs at startup, after every config reload, and once a download finishes.
    /// </summary>
    private void CheckSetup(bool chirpOnSuccess)
    {
        if (FfmpegLocator.Resolve(_cfg.FfmpegPath) == null)
        {
            bool firstTime = !_ffmpegMissing;
            _ffmpegMissing = true;
            Log.Write(FfmpegLocator.NotFound(_cfg.FfmpegPath).Message);
            UpdateTooltip();
            // Asked once on its own; after that the hotkey and the tray menu ask again.
            if (firstTime && !_downloading) _msg.Post(OfferFfmpegDownload);
            return;
        }
        _ffmpegMissing = false;
        UpdateTooltip();

        var cfg = _cfg;
        Task.Run(() =>
        {
            try { MachineProbe.Refresh(cfg); }
            catch (Exception ex) { Log.Write("machine probe failed: " + ex.Message); }

            if (_msg.IsDisposed) return;
            _msg.Post(() =>
            {
                if (!ReferenceEquals(cfg, _cfg)) return;   // superseded by a newer reload
                if (FallBackToWorkingProfile()) return;    // its own reload re-runs all this
                WarnAboutMissingAudio();
                ValidateProfileAsync(chirpOnSuccess);
            });
        });
    }

    /// <summary>
    /// The profiles were tuned on an AMD card. On any other GPU the selected one cannot
    /// encode at all, so switch - once, the first time it is found - to the first profile in
    /// the file whose encoder demonstrably works here. File order is the preference order.
    /// Only ever once per run: after that, choosing a profile is the user's business.
    /// </summary>
    private bool FallBackToWorkingProfile()
    {
        if (_profileFallbackTried) return false;
        var broken = MachineProbe.BrokenEncoder(_cfg, _cfg.Profile);
        if (broken == null) return false;
        _profileFallbackTried = true;

        var replacement = _cfg.Profiles.Keys.FirstOrDefault(p =>
            MachineProbe.KnownToWork(_cfg, p) &&
            (_cfg.BackendFor(p) != CaptureBackend.Wgc || WgcCapture.IsSupported()));

        if (replacement == null)
        {
            Log.Write($"profile '{_cfg.Profile}' needs {broken}, which this PC lacks, and no " +
                      "other profile has an encoder that works here");
            NotifyQuiet("No working video encoder",
                   $"{broken} is not available on this PC and no profile offers an alternative. " +
                   "See the log.");
            return false;
        }

        var encoder = MachineProbe.VideoEncoders(_cfg.ProfileArgs(replacement)).FirstOrDefault();
        if (!Config.TrySetProfileInFile(_cfgPath, replacement, out var err))
        {
            Log.Write($"could not switch to profile '{replacement}': {err}");
            return false;
        }

        Log.Write($"profile '{_cfg.Profile}' needs {broken}, which this PC lacks; " +
                  $"switched to '{replacement}' ({encoder})");
        NotifyQuiet($"Recording with {encoder}",
               $"{broken} is not available on this PC, so the profile is now '{replacement}'. " +
               "Change it any time from the tray menu.");
        ReloadConfig(chirpOnSuccess: false);
        return true;
    }

    private void WarnAboutMissingAudio()
    {
        if (_audioWarned) return;
        var dev = MachineProbe.MissingAudioDevice(_cfg, _cfg.Profile);
        if (dev == null) return;
        _audioWarned = true;
        Log.Write($"audio device '{dev}' is not installed; recordings will have no sound");

        // Only the device the add-on provides can be fixed by installing the add-on. A profile
        // naming some other device gets the plain notice.
        if (dev.Equals("virtual-audio-capturer", StringComparison.OrdinalIgnoreCase) &&
            !AudioAddon.WasDeclined)
        {
            OfferAudioAddon(askedByUser: false);
            return;
        }
        NotifyQuiet("Recordings will have no sound",
               $"The audio device '{dev}' is not installed." +
               (dev.Equals("virtual-audio-capturer", StringComparison.OrdinalIgnoreCase)
                   ? " Install it from the tray menu." : string.Empty));
    }

    /// <summary>
    /// Downloads and runs the screen-capture-recorder installer, which is what provides
    /// virtual-audio-capturer. Windows asks for admin rights once; nothing else is asked.
    /// </summary>
    private void OfferAudioAddon(bool askedByUser)
    {
        if (_audioInstalling || _offerOpen) return;

        bool yes;
        _offerOpen = true;
        try
        {
            yes = Native.AskQuietly(_msg.Handle,
                "Recordings will have no sound: the add-on that lets headless-recorder hear your " +
                "speakers is not installed.\n\n" +
                $"Install it now? It is the free {AudioAddon.Name} project from GitHub, " +
                $"{AudioAddon.SizeHint}. Windows will ask for permission, and will say the " +
                "publisher is unknown because the installer is not signed.\n\n" +
                "Choose No to record without sound. You can install it later from the tray menu.",
                AppInfo.Name);
        }
        finally { _offerOpen = false; }

        if (!yes)
        {
            Log.Write("sound add-on install declined");
            if (!askedByUser) AudioAddon.RememberDeclined();
            return;
        }

        _audioInstalling = true;
        _downloadPct = 0;
        _downloadBar?.Dispose();   // the other download may still have its bar up
        _downloadBar = DownloadBar.TryShow("Downloading sound add-on", () => _downloadPct);
        Log.Write("installing " + AudioAddon.Name);

        Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                await AudioAddon.InstallAsync(p =>
                {
                    _downloadPct = p;
                    // The download is the only part with measurable progress; once it is done
                    // Windows' own prompt and the silent install take over, so the bar goes.
                    if (p >= 100 && !_msg.IsDisposed)
                        _msg.Post(() => { _downloadBar?.Dispose(); _downloadBar = null; });
                }).ConfigureAwait(false);
            }
            catch (Exception ex) { error = ex; }

            if (_msg.IsDisposed) return;
            _msg.Post(() =>
            {
                _audioInstalling = false;
                _downloadBar?.Dispose();
                _downloadBar = null;

                if (error is AudioAddon.DeclinedException)
                {
                    Log.Write("sound add-on: " + error.Message);
                    NotifyQuiet("Sound add-on not installed", "Recordings will have no sound.");
                    return;
                }
                if (error != null)
                {
                    Log.Write("sound add-on install failed: " + error);
                    NotifyQuiet("Sound add-on install failed", error.Message);
                    return;
                }

                Log.Write(AudioAddon.Name + " installed");
                NotifyQuiet("Sound add-on installed", "Recordings will include sound from now on.");
                _audioWarned = false;
                CheckSetup(chirpOnSuccess: false);   // re-lists audio devices
            });
        });
    }

    private void OfferFfmpegDownload()
    {
        if (_downloading)
        {
            NotifyQuiet("Still downloading FFmpeg", $"{_downloadPct}% done.");
            return;
        }
        if (_offerOpen) return;   // a second hotkey press while the question is up

        var dest = FfmpegDownload.Destination();
        bool yes;
        _offerOpen = true;
        try
        {
            yes = Native.AskQuietly(_msg.Handle,
                "headless-recorder needs FFmpeg to record, and it was not found on this PC.\n\n" +
                "Download it now? It is a free build from the FFmpeg-Builds project on GitHub, " +
                $"{FfmpegDownload.SizeHint}, saved to:\n\n{dest}\n\n" +
                "Or choose No and put ffmpeg.exe next to headless-recorder.exe yourself.",
                AppInfo.Name);
        }
        finally { _offerOpen = false; }

        // Someone may have dropped ffmpeg.exe in place while the question was up.
        if (FfmpegLocator.Resolve(_cfg.FfmpegPath) != null)
        {
            CheckSetup(chirpOnSuccess: false);
            return;
        }

        if (!yes)
        {
            Log.Write("ffmpeg download declined");
            return;
        }

        _downloading = true;
        _downloadPct = 0;
        UpdateTooltip();
        Log.Write("downloading ffmpeg to " + dest);
        _downloadBar?.Dispose();   // the other download may still have its bar up
        _downloadBar = DownloadBar.TryShow("Downloading FFmpeg", () => _downloadPct);

        Task.Run(async () =>
        {
            string? path = null;
            Exception? error = null;
            try { path = await FfmpegDownload.RunAsync(p => _downloadPct = p).ConfigureAwait(false); }
            catch (Exception ex) { error = ex; }

            if (_msg.IsDisposed) return;
            _msg.Post(() =>
            {
                _downloading = false;
                _downloadBar?.Dispose();
                _downloadBar = null;
                if (error != null)
                {
                    Log.Write("ffmpeg download failed: " + error);
                    NotifyQuiet("FFmpeg download failed",
                           error.Message + " You can put ffmpeg.exe next to headless-recorder.exe instead.");
                    UpdateTooltip();
                    return;
                }

                Log.Write("ffmpeg installed at " + path);
                NotifyQuiet("FFmpeg is ready", "Press the hotkey to record.");
                CheckSetup(chirpOnSuccess: false);
            });
        });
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
            _msg.Post(() =>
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
            });
        });
    }

    // ---------- shutdown ----------

    /// <summary>
    /// Starts an elevated copy (one Windows permission prompt) and quits, for a game that runs
    /// as administrator. The new copy waits for this one to let go of the singleton. Declining
    /// the prompt leaves this copy running as it was.
    /// </summary>
    private void RestartElevated()
    {
        if (_state != State.Idle || string.IsNullOrEmpty(Environment.ProcessPath)) return;
        try
        {
            bool customConfig = !string.Equals(Path.GetFullPath(_cfgPath), Path.GetFullPath(Config.DefaultPath),
                                               StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = AppInfo.RestartedArg + (customConfig ? $" --config \"{_cfgPath}\"" : ""),
            };
            Process.Start(psi)?.Dispose();
            Log.Write("restarting as administrator");
            Quit();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Log.Write("restart as administrator: the permission prompt was declined");
        }
        catch (Exception ex)
        {
            Log.Write("restart as administrator failed: " + ex.Message);
            Sounds.Error();
        }
    }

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
        UiLoop.Quit();
    }

    public void Dispose()
    {
        try
        {
            _elevationWatch?.Dispose();
            _poller.Dispose();
            if (_registeredHotkey.Length > 0) Win32.UnregisterHotKey(_msg.Handle, HotkeyId);
            if (_registeredShotHotkey.Length > 0) Win32.UnregisterHotKey(_msg.Handle, ScreenshotHotkeyId);
            if (_registeredShotAllHotkey.Length > 0) Win32.UnregisterHotKey(_msg.Handle, ScreenshotAllHotkeyId);
            if (_registeredShotWindowHotkey.Length > 0)
                Win32.UnregisterHotKey(_msg.Handle, ScreenshotWindowHotkeyId);
            for (int n = 1; n <= RecordMonitorHotkeys; n++)
                if (_registeredMonitorHotkeys[n - 1].Length > 0)
                    Win32.UnregisterHotKey(_msg.Handle, RecordMonitorHotkeyBase + n);
        }
        catch { }

        CloseHud();
        _downloadBar?.Dispose();
        _watcher?.Dispose();
        _tray.Dispose();
        _msg.Dispose();

        // The icons outlive the tray item they were handed to, so they are ours to destroy.
        foreach (var h in new[] { _idleIcon, _recIcon })
        {
            if (h != IntPtr.Zero) { try { Win32.DestroyIcon(h); } catch { } }
        }
    }
}
