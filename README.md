# headless-recorder

A screen recorder and screenshot tool for Windows that lives in the tray. Press a hotkey,
click a window or drag a region, and you have an MP4 or a screenshot on the clipboard. No
window to manage, no setup, one exe.

- **Record** a window, a region or a whole display to MP4, with the sound your PC is playing.
- **Screenshot** the same way, straight to the clipboard, optionally saved as PNG too.
- **Capture open menus**, including right-click menus with submenus open.
- **Sharp text.** Recordings keep text crisp by default, where most recorders smear it.
- **A live readout** of time, frame rate and file size that is on screen but not in the video.
- **One file.** `headless-recorder.exe` writes its own settings and fetches FFmpeg if you do not have it.

## Requirements

- Windows 10 version 2004 or newer, 64-bit.
- [FFmpeg](https://ffmpeg.org/), which does the actual encoding. If it is not found, the
  recorder offers to download it for you on first run.
- Nothing else. No .NET runtime, no drivers, no audio add-on.

## Install

Download `headless-recorder.exe` from the
[latest release](https://github.com/AceOfSwords/headless-recorder/releases/latest), or
[build it](#build) from source. What changed in each version is in [CHANGELOG.md](CHANGELOG.md).

1. Put `headless-recorder.exe` in a folder of its own, for example `C:\Recorder`. It keeps its
   settings file (`headless-recorder.yaml`) next to itself.
2. Run it. If Windows says "Windows protected your PC", click **More info**, then **Run
   anyway**: the exe is not code-signed, which is all that warning is about. The first time, it asks where to save recordings (cancel to use
   `Videos\Recordings`), and offers to download FFmpeg (~90 MB, into an `ffmpeg` folder next to
   the exe) if it cannot find one.
3. A grey circle appears in the tray. That is the whole app.

To have it start with Windows, tick **Start with Windows** in the tray menu.

**Upgrading from `recorder.exe`.** The app used to be called just `recorder`. Quit the old one
from its tray icon, put `headless-recorder.exe` in the same folder, run it, and delete
`recorder.exe`. On its first run it takes over everything the old one had: `recorder.yaml`
becomes `headless-recorder.yaml`, the log and any downloaded FFmpeg move to
`%LOCALAPPDATA%\headless-recorder`, and **Start with Windows** is pointed at the new exe.

## Record a video

Press **Ctrl+Shift+5**, then:

| Do this | To record |
|---|---|
| Click a window | that window, even if something covers it later |
| Drag a rectangle | that region |
| Click the bare desktop | the whole display under the mouse |
| Esc or right-click | nothing (cancel) |

A soft knock and a red tray icon mean it is recording. Press **Ctrl+Shift+5** again to stop: a
lower knock, and an MP4 appears in your recordings folder, named like
`2026-08-28_143210_Elden Ring.mp4`.

A recording also stops by itself if the window you recorded closes, if the drive gets low on
space, or after a time limit you can set. It tells you why, and the file is saved normally.

### Record a whole screen at once (games in exclusive fullscreen)

Press **Ctrl+Shift+7**, **Ctrl+Shift+8** or **Ctrl+Shift+9** to record monitor 1, 2 or 3
straight away, with no selection screen. Monitor 1 is your main display (the one marked "Make
this my main display" in Display Settings); the others follow left to right as they are
arranged there. With fewer monitors, a higher number takes the last one, so
Ctrl+Shift+9 on a two-monitor desk records monitor 2. Press the same keys again, or
Ctrl+Shift+5, to stop.

This is the way to record a game in exclusive fullscreen. The selection screen takes the focus,
and such a game drops to the desktop when it loses it; these keys never take the focus, so the
game never notices. When a fullscreen game fills the monitor, the file is named after it, and
the on-screen readout stays hidden (a window on top is what can knock a game out of
fullscreen), so listen for the knocks to know it started and stopped.

## Take a screenshot

Press **Ctrl+Shift+4** and select exactly as for a recording. The image goes to the clipboard,
silently, ready to paste anywhere. To also save it as a PNG, turn on **Also save to the folder**
under **Screenshot settings** in the tray menu. Screenshots are saved with your recordings
unless you give them a folder of their own.

What you get is what the selection screen showed: the screen as it was when you pressed the
keys, so switching to another window straight after clicking does not change the picture. A
window you click is the exception, captured as itself, even where something else covers it.

**Menus can be captured.** Open a menu (a right-click menu, a tray menu), press
**Ctrl+Shift+4** and click it. A menu with submenus open is taken whole.

**No selection needed:** **Ctrl+Shift+1** takes every display on one image, and
**Ctrl+Shift+2** the window that has the focus (every display, if only the desktop has it).
Both are taken the moment you press the keys, go to the clipboard the same way, work in
fullscreen games, and also work while recording.

The mouse pointer is left out of screenshots and recordings unless you turn on **Show cursor**.
In a screenshot it is drawn where it was when you pressed the keys.

## The tray menu

Click the tray icon, left or right. Clicking it never starts a recording by itself.

- **Record video** / **Take screenshot** - the same as the hotkeys. While recording, the first
  item becomes **Stop recording** with the elapsed time.
- **Open recordings folder** - with the latest recording selected.
- **Recording settings** - the folder, **Show cursor**, and the profile (see below).
- **Screenshot settings** - the folder, **Show cursor**, and whether to save to the folder.
- **Start with Windows**, **Restart as administrator** (for games that run as administrator),
  **Edit config file**, **Show log**, **Quit**.

If something needs attention, it gets its own item at the top, such as **Download FFmpeg...**
or **Config error - show log**.

## Choosing a profile

A profile is a set of encoder settings. Switch it under **Recording settings** in the tray
menu. Profiles your PC cannot run are greyed out.

| You are recording | Profile |
|---|---|
| Games and anything else, on an AMD graphics card *(default)* | `wgc` |
| The same, smaller files | `wgc_small` |
| Games, on an AMD RX 7000 or 9000, in AV1 *(untested, see below)* | `wgc_av1` |
| Games, on an NVIDIA card | `wgc_nvenc` |
| Games, on Intel graphics | `wgc_qsv` |
| Code, terminals, coloured text that must stay exact | `wgc_desktop` |

Without an AMD card the default cannot run, and the recorder switches by itself to the first
profile that works on your PC, and tells you so.

**About `wgc_av1`.** AV1 is a newer format that can make smaller files at the same quality,
but only AMD RX 7000 and 9000 cards can encode it; on older cards the profile is greyed out.
Its settings are a cautious first guess, not yet checked on a real card, so expect larger
files than it will eventually make. AV1 plays in current browsers, VLC and mpv, but older
phones and some editors cannot open it.

**When to use `wgc_desktop`.** Windows draws text with thin coloured edges to make it look
sharp. Most video stores colour at a quarter of the resolution, which turns those edges into a
muddy, washed-out blur: small coloured text, like code in an editor, comes out grubby.
`wgc_desktop` keeps full colour (called 4:4:4), so text looks as it did on screen. Graphics-card
encoders cannot do this, at least on AMD, so `wgc_desktop` encodes on the CPU instead. That
costs several cores - fine on a desktop, but not while playing, which is why games use `wgc`:
it costs the game almost nothing, and game text is not drawn that way, so it loses nothing
you can see.

**The catch is playback.** Full-colour videos play in VLC, mpv and other FFmpeg-based desktop
players, but not on iPhones, in Safari or in the Windows Films & TV app. If a recording has to
play there, use `wgc`, or change `yuv444p` to `yuv420p` in the `wgc_desktop` profile in the
config file.

## Sound

Whatever your PC is playing is recorded along with the video, from the default playback
device. There is nothing to install. Microphones are not recorded.

If the recording sounds quiet, turn up the volume in the app that is playing. On most PCs the
recording is taken before Windows' own volume control, so the speaker volume makes no
difference to it.

## The on-screen readout

While recording, a small panel shows the profile, the elapsed time, the frame rate, the file
size so far and any dropped frames. It turns amber if frames start being lost. It never takes a
click or focus, and **it is not in the recording**. It cannot appear over games running in
exclusive fullscreen; borderless fullscreen is fine. Its position, size and opacity are under
`hud:` in the config file.

## Settings

Everything is in `headless-recorder.yaml` next to the exe. Open it with **Edit config file** in the tray
menu. Save it and the change applies straight away; a mistake gets two low knocks and the last
working settings stay in force, so a typo cannot break the hotkey. The file is commented
throughout. The settings people usually change:

| Setting | What it does |
|---|---|
| `hotkeys:` `capture`, `screenshot`, `screenshot_all`, `screenshot_window`, `record_monitor_1` to `_3` | the hotkeys, like `"Ctrl+Shift+5"` |
| `output:` `directory` | where recordings go |
| `output:` `filename` | the file name pattern |
| `output:` `max_minutes` | stop automatically after this long (0 = no limit) |
| `output:` `min_free_gb` | stop before the drive gets this full |
| `capture:` `fps` | the frame rate, 60 by default |
| `hud:` `enabled`, `corner`, `opacity`, `width` | the on-screen readout |
| `profile` | the profile, as in the tray menu |

Your settings file is never rewritten by an update, so new options do not appear in it by
themselves. To get the current defaults, delete `headless-recorder.yaml` and run the recorder again (it
asks for the recordings folder once more), or copy the new parts over from a fresh one.

## Troubleshooting

- **First look at the log**: **Show log** in the tray menu, or
  `%LOCALAPPDATA%\headless-recorder\headless-recorder.log`. Two low knocks always mean something is in it.
- **`headless-recorder --check`** checks the settings, lists your displays and test-runs every profile.
- **The hotkeys do nothing in a game.** Many games switch off other programs' hotkeys while
  they have the focus. The recorder notices and catches the keys anyway, and the log says
  "arrived only through polling" when it had to. If they still do nothing, the game probably
  runs as administrator, which no normal program's keys can reach; the log then names it.
  Choose **Restart as administrator** in the tray menu (one Windows permission prompt). With
  **Start with Windows** on, it then also starts as administrator at every login, through a
  scheduled task, since Windows never elevates the usual startup entry; the menu item reads
  **Start with Windows (as administrator)**. Turning that off later needs the recorder to be
  running as administrator too. Keep the exe under `C:\Program Files` if you use this: in a
  folder like `C:\Recorder`, anything you run could replace the exe and be started as
  administrator at the next login without a prompt.
- **The video will not play on a phone or in Safari.** See [the catch](#choosing-a-profile)
  above.
- **The readout turns amber (dropped frames).** The PC cannot keep up: record a smaller region,
  lower `capture.fps`, or, for games, use a graphics-card profile.
- **A yellow border around the recording on Windows 10.** Windows 10 insists on it while a
  window is being captured; Windows 11 does not.
- **A game shows black in the selector.** Games in exclusive fullscreen can appear black in the
  selection screen. The recording is fine; for a screenshot, press **Ctrl+Shift+2** while the
  game has the focus, or **Ctrl+Shift+1**, which need no selection screen.

## Known limits

- The recorded area is fixed when you start. A recorded window can move, but resizing it
  mid-recording leaves stale edges.
- A region cannot span two displays.
- No pause: stop and start again.
- **Ctrl+Shift+4** does nothing while recording (its selection screen would be in the video);
  Ctrl+Shift+1 and Ctrl+Shift+2 still work.
- Only classic Windows menus are recognised when you click them. For others, such as the newer
  Windows 11 Explorer menu, drag a region around the menu instead.

## Command line

```
headless-recorder --check                   validate the config, list displays, test every profile
headless-recorder --windows                 list the windows the selector would offer
headless-recorder --record-monitor 0        record a display without the selector
                  [--seconds 6] [--region x,y,w,h]
headless-recorder --screenshot-monitor 0    screenshot a display to the clipboard (and folder)
headless-recorder --screenshot-all          the same, every display on one image
headless-recorder --download-ffmpeg         fetch FFmpeg into the ffmpeg folder beside the exe
headless-recorder --config <path>           use a specific config file
```

## Build

```
dotnet build                     # debug
dotnet publish -c Release        # single self-contained, trimmed exe, ~11 MB
```

Requires the .NET 10 SDK. Only `headless-recorder.exe` needs copying. The downloads on the
Releases page are built by GitHub when a version tag is pushed; see
[Releasing](docs/engineering.md#releasing). Before changing anything about
trimming or updating dependencies, read [Trimming](docs/engineering.md#trimming): it explains
what silently breaks and the two commands that check for it.

## How it works

FFmpeg does the media work; the recorder is the controller around it, written in plain Win32
with no UI framework. Frames are captured with Windows.Graphics.Capture, sound with WASAPI
loopback, and both are piped to FFmpeg. The design, and the measurements behind every default,
are in [docs/engineering.md](docs/engineering.md).

## Licence

MIT - see [LICENSE](LICENSE).
