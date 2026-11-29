# recorder

Headless Windows screen recorder. One hotkey, one tray icon, no UI. FFmpeg does the media
work; this is the controller around it.

## What this is, and what it assumes

A personal tool, built and tuned against one machine, published in case the measurements are
useful to someone else. It assumes:

- **Windows 10 2004 (19041) or newer.** WGC capture needs it; so does the uncapturable HUD.
- **Tuned on an AMD GPU, an RX 6950 XT.** The measured profiles encode with `hevc_amf`. At
  startup every encoder the profiles name is tested with a real three-frame encode, and if the
  selected one does not work on this PC the recorder switches once to the first profile that
  does - `wgc_nvenc`, `wgc_qsv`, then `wgc_x264` on the CPU - and says so in a notification.
  Those three are reasonable starting points, **not** measured results: every number in this
  file was taken on AMD and will not carry over.
- **The default is the CPU, not the GPU.** `wgc_x264` encodes H.264 4:4:4 with x264, the only
  way to keep text sharp (see below); the GPU encoders here are 4:2:0 only. For games, switch
  to `wgc` in the tray, which costs the game almost nothing.
- **FFmpeg.** Looked for beside `recorder.exe`, then in an `ffmpeg` folder beside it, then on
  PATH; `ffmpeg_path` overrides that. If none is found the tray offers to download one (~90 MB,
  the gpl-shared build from [FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds),
  checksum-verified) into that `ffmpeg` folder. `recorder --download-ffmpeg` does the same
  from a script.
- **System audio, captured by the recorder itself.** Whatever the default playback device is
  playing is recorded with Windows' own loopback capture (WASAPI) and handed to FFmpeg on a
  named pipe, so there is nothing to install for sound. On a PC with no playback device the
  recording goes ahead without it. Microphones are deliberately out of scope.

  Configs written before this used the `virtual-audio-capturer` DirectShow device from
  screen-capture-recorder, and still work. For those only, the tray offers to install it if it
  is missing (a pinned, checksum-verified 58 MB installer, an admin prompt, an unsigned-publisher
  warning). That device drops sound whenever FFmpeg falls behind on reading it - see
  [the audio notes](#system-audio) - so deleting an old `recorder.yaml` to get the current
  profiles is worth it.

So sharing it is: send `recorder.exe`. On first run it asks where to save, offers to fetch
FFmpeg, and picks an encoder the machine has. `recorder --check` shows what it found.

The numbers throughout this file were measured on an RX 6950 XT at 3440x1440x60, mostly against
Path of Exile 2. They are recorded because several of them are counter-intuitive and two of them
contradict AMD's own tuning guide.

## Use

Run `recorder.exe`. A grey circle appears in the tray. Nothing else opens.

Press **Ctrl+Shift+F9**:

- **move the mouse** — the window under the cursor is outlined with a dashed border
- **click** — records that window
- **drag** — records that rectangle
- **click bare desktop** — records the whole display under the cursor
- **Esc or right-click** — cancel

It knocks softly and the icon turns red. Press **Ctrl+Shift+F9** again to stop: a lower knock, and an MP4
lands in your recordings folder, named like `2026-08-28_143210_Elden Ring.mp4`.

### Screenshots

Press **Ctrl+Shift+4** and select exactly as for a recording: click a window, drag a region,
or click bare desktop for the whole display. Silently - no sound and no notification unless
something fails - the image is on the clipboard, ready to paste. It is not saved anywhere unless you
turn on **Also save to the folder** under **Screenshot settings** in the tray menu; then a PNG
also lands next to your recordings, and **Open screenshots folder** appears in the menu.
Screenshots follow the recordings folder, even when it changes, until you give them a folder of
their own with **Change folder...**; **Use the recordings folder** puts them back.

**Menus can be captured.** Open the menu - a right-click menu, a tray menu, this app's own -
press **Ctrl+Shift+4**, and click it. A menu with submenus open is taken whole, every level in
one picture. The selector closes any open menu the moment it appears, so menus and dragged
regions are cut from the screen as it was when the hotkey was pressed, not taken afterwards.

A clicked window is captured live, as itself, through the same Windows.Graphics.Capture path
recording uses, so whatever is covering part of it is not in the picture. The clipboard gets
both a PNG, which browsers, Office and Discord take, and a plain bitmap for older programs such
as Paint. The mouse pointer is left out unless `screenshot.draw_mouse` is on; with it on, a
dragged region is captured live too, because the frozen screen has no pointer in it. The
screenshot hotkey is ignored while recording, because the selection overlay would end up in
the video.

### Tray menu

Left- or right-click the tray icon. Clicking it never starts a recording by itself.

- **Record video** and **Take screenshot** do what the two hotkeys do; the hotkeys are shown
  beside them. While recording, the first item is **Stop recording** with the elapsed time.
- **Open recordings folder** opens it in Explorer, with the last recording selected if there is
  one from this session. **Open screenshots folder** is only there while screenshots are being
  saved.
- **Recording settings** shows where recordings go, changes the folder, and switches the
  profile. Profiles whose encoder this PC lacks are greyed out, and so is everything here
  while a recording is running, since a change would only apply to the next one.
- **Screenshot settings** shows where screenshots go, gives them their own folder or puts them
  back with the recordings, and turns saving on and off.
- **Edit config file** opens `recorder.yaml` in its usual editor, or in Notepad if nothing on
  the PC opens `.yaml` files. Saving it is enough: the file is watched and reloaded.

When something needs attention, it gets an item of its own: **Config error - show log** at the
very top, and **Download FFmpeg...** just under the two actions (or **Install sound add-on...**,
for an old config that still uses the dshow audio device).

## Configuration

Everything lives in `recorder.yaml` next to the exe, and the exe writes it itself on first
run - `recorder.exe` alone is a complete install. That first run also asks once where to save
recordings; cancel and it uses `%USERPROFILE%/Videos/Recordings`. Nothing is asked again, and
the folder can be changed any time from **Recording settings** in the tray menu. An existing config is never touched: it is
hand-edited, and losing those edits to a silent rewrite would be worse than missing a new
default, so a new setting added later has to be copied in by hand (the log says when a config
was generated). Delete the file to get the current defaults back.

Edit it and save; changes apply to the next recording without a restart. The selected profile is dry-run for 0.2s on every save, so
a typo gets two low knocks and the last working config stays active — a bad edit cannot
break your hotkey.

The FFmpeg command is not abstracted. `profiles:` holds raw argv with placeholders
(`{w} {h} {x} {y} {monitor} {fps}`) substituted at capture time. Codec, rate control,
filters, audio and container are config edits, never code changes.

### Capture backends

There are two ways frames get grabbed, and which one a profile uses is derived from its argv
(`capture.backend: auto`), so switching is a one-line change of `profile:`.

| | `ddagrab` | `wgc` |
|---|---|---|
| API | Desktop Duplication | Windows.Graphics.Capture |
| Who captures | FFmpeg itself | this app, piped to FFmpeg as rawvideo bgra |
| Window capture | a screen rectangle | the actual window — survives moving and occlusion |
| Under a GPU-saturating game | degrades hard (see below) | different scheduling path; **untested here** |
| Injection / anti-cheat risk | none | none |

**How `wgc` moves a frame.** Capture, then one `ID3D11VideoProcessor` blit that crops, scales
and converts BGRA to NV12 on the video hardware, then a readback, then the pipe. NV12 halves
the bytes for nothing: `hevc_amf` encodes 4:2:0 whatever it is handed, so shipping full 4:4:4
BGRA spends chroma bandwidth the encoder discards on arrival. Surplus frames are dropped
before the copy, not after - WGC delivers one frame per presentation, measured at 135/s
against a requested 60, and ffmpeg was throwing the excess away at the far end after the bus
had already been paid for it.

Measured at 3440x1440x60, per second of capture:

| | bytes over the bus |
|---|---|
| BGRA at the delivered rate | ~2.7 GB/s |
| BGRA capped to 60 | 1.25 GB/s |
| NV12 capped to 60 *(current)* | 0.44 GB/s |
| NV12 capped, `scale: 0.67` | 0.20 GB/s |

**`wgc_x264` is 4:4:4, for sharp text.** Windows draws text with ClearType, which puts thin
coloured fringes on each letter's edges. 4:2:0, one colour sample per 2x2 block of pixels,
averages the fringes into a muddy, washed-out halo: a music player's track list stays sharp,
but its coloured text comes out grubby. `wgc_x264` keeps a colour per pixel
(`-pix_fmt yuv444p`), so text comes out as it was on screen, for about 15% more data. The GPU
profiles stay 4:2:0 because the AMD encoders accept nothing else (`hevc_amf`, `h264_amf` and
`av1_amf` take only `nv12`/`yuv420p`). A profile that encodes 4:4:4 is sent BGRA frames
automatically, whatever `pixel_format` says, because NV12 has already halved the colour;
`scale` has no effect on it. The catch is playback: H.264 4:4:4 plays in VLC, mpv and
ffmpeg-based players, but Safari, iPhones, the Windows Films & TV app and some phone players
refuse it. If a recording has to play there, change `yuv444p` to `yuv420p` in the profile.

**Why `wgc` exists.** Desktop Duplication hands over frames when the *desktop compositor* is
scheduled. A game holding the 3D engine at ~99% starves the compositor, so DDA delivers 20–40
fps with heavy jitter regardless of encoder settings — measured directly here, and the reason
capturing Path of Exile 2 at 100+ fps does not produce a 60 fps file. WGC is tied to the
target window's own presentation instead. It is **not** a graphics hook: nothing is injected,
so there is no anti-cheat exposure, but it still reads out of VRAM and may still queue behind
a saturated GPU. Measured here it is decisively better: 47.8 fps with dropped frames under
load on ddagrab, against 58.8 fps and **zero** dropped on WGC.

Two things to know when testing it:

- On Windows 10 the yellow capture border cannot be turned off (`IsBorderRequired` needs
  Windows 11 22000+), so it may show at the frame edges. The log says when this applies.
- Timing comes from `-use_wallclock_as_timestamps 1`. If playback speed looks wrong, set
  `-fps_mode cfr` in a copy of the profile - but only if delivery holds at `capture.fps`.
- No `-shortest`: both pipes are the recorder's and both close at stop, so FFmpeg sees each
  input end. (A profile that still uses the dshow audio device needs it back, because that
  device never ends by itself.)
- `-probesize 32` on the audio input is required. Without it FFmpeg spends ~4s analysing the
  raw audio stream before reading any video, and the capture queue overflows: a 25s test
  dropped 117 frames, all in the first 4.3s. With it, none.

After every recording the log reports the **real** frame rate, counted from the finished file:

```
real rate: 464 frames in 7.8s = 59.4 fps (requested 60)
wgc 3440x1440 nv12: 486 captured, 486 written, 0 dropped (pipe backed up), 575 skipped (over rate), 0 size mismatches, 62.0 fps
```

`dropped` is the number that matters: frames captured and then thrown away because the pipe
could not take them. `skipped` is not a loss - those are frames beyond `capture.fps` that were
never wanted. If `dropped` is non-zero, lower `capture.scale`.

That number is the point of comparison between the two backends. The container header always
claims the *requested* rate whatever arrived, which is what hid this problem for so long.

### Profiles

Sizes and VMAF are per 30s of **3440x1440**60 Path of Exile 2 - the reference clip used
throughout this README.

| Profile | Codec | Size | VMAF | Cost |
|---|---|---|---|---|
| `wgc_x264` *(default)* | H.264 crf23 4:4:4 via WGC | - | - | CPU + a pipe |
| `wgc` | HEVC cqp26 via WGC | 138 MB | 96.4 | GPU + a pipe |
| `wgc_small` | HEVC cqp30 via WGC | 78 MB | 88.9 | GPU + a pipe |
| `ddagrab_fallback` | HEVC cqp26 via ddagrab | - | - | GPU; drops frames under load |

`ddagrab_fallback` is not a quality choice. It exists because Desktop Duplication is the only
capture path available below Windows 10 2004 (19041), and because it is the control experiment:
ffmpeg captures by itself there, so none of this app's capture code is involved. Footage wrong
under `wgc` and right under the fallback means the bug is ours. Its encoder settings are
identical to `wgc` on purpose, so capture method is the only variable.

### On-screen readout

While recording, a small overlay shows the profile, elapsed time, the real frame rate, the
file size so far and the dropped count,
turning amber the moment frames start being lost. It sits in a corner of the captured area,
never takes focus and never takes a click.

**It is not in the recording.** `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` makes DWM
omit the window from every capture path while leaving it on screen. If that call fails the HUD
does not open at all - a readout burned into the footage is worse than no readout. Needs
Windows 10 2004 (19041) or newer. Verified by recording the display the HUD was drawn on and
checking its exact rectangle in the output: 0.0% of the marker colour present.

It will not appear over a true fullscreen-exclusive game, the same limitation every overlay
has; borderless fullscreen is fine.

Configure under `hud:` - `enabled`, `corner`, `opacity`, `width`.

## CLI

```
recorder --check                     validate config, list displays, dry-run every profile
recorder --windows                   dump what the selector would offer for highlighting
recorder --record-monitor 0          record a display non-interactively
         [--seconds 6]
recorder --screenshot-monitor 0      screenshot a display to the clipboard (and folder)
recorder --download-ffmpeg           fetch FFmpeg into the ffmpeg folder beside the exe
recorder --config <path>             use a specific recorder.yaml
```

`--check` is the first thing to run if anything misbehaves. It prints the exact argv built.

## Design notes

Recording goes to MKV and is losslessly remuxed to MP4 after a clean stop, so a crash or
forced kill still leaves a playable file. Stopping writes `q` to FFmpeg's stdin so the
encoder flushes and the container is finalised; killing is a fallback only, and the log says
when it happened.

State is an explicit machine (Idle → Selecting → Starting → Recording → Stopping), never
"is the process alive". If FFmpeg dies mid-recording you get the two low error knocks, a balloon, and
the argv plus stderr tail in `%LOCALAPPDATA%\recorder\recorder.log`.

### System audio

System audio only; microphones are deliberately out of scope. It is captured in-process with
WASAPI loopback (48 kHz float stereo, Windows converting whatever the device runs at) and
written to FFmpeg as raw PCM on a named pipe, the `{audio}` input in the profiles.

It replaced the `virtual-audio-capturer` dshow device because of a bug that device could not
avoid. FFmpeg 7 keeps its inputs within ~100 ms of each other and stops reading whichever runs
ahead, and x264's lookahead, or a static window producing a frame every few seconds, keeps the
video behind. The dshow device buffers ~15s and starts dropping at 62% full, so after about ten
seconds a recording lost a quarter to half of every second, which plays as audio that speeds
up. Reproduced on its own with FFmpeg: audio alone, nothing lost; plus a video pipe into x264,
4-7s lost per 20-50s. The pipe never drops - the stall now waits in the recorder's queue, logged
at stop as `queue peak` (7.6s in one x264 test, with every sample delivered).

- **Timing.** Loopback sends nothing while nothing plays, and stamps each packet with the QPC
  time of its first sample. The timeline is anchored to the moment FFmpeg read the first video
  frame - the moment `-use_wallclock_as_timestamps` calls zero - packets are placed by their
  stamps, and silence fills what the device did not send. Measured with a flash and a tone at
  5, 19 and 33 s: the tone landed 39 ms late, 18 ms early and 1 ms early, within one frame at
  24 fps, with no drift.
- **The stop knock** is not recorded: audio capture ends before it plays.
- **A device that goes away** mid-recording (headphones unplugged) becomes silence, and the
  capture retries the new default device every second, with Windows converting its format.
  Written for, not yet tested by unplugging anything.
- **Drift** between the sound card's clock and QPC is corrected in 20 ms steps, which could be
  heard as a tiny gap every few minutes in a very long recording. Not yet measured over hours.

There is no UI framework. The tray icon, menu, HUD and selector overlay are plain Win32 -
`Shell_NotifyIcon`, `TrackPopupMenuEx`, a registered window class with a managed WndProc, and
GDI for the drawing. That began as a size decision and stayed for a better reason: Windows
Forms makes an app untrimmable (`NETSDK1175`), so dropping it is worth far more than the ~24 MB
WinForms itself cost. Measured:

| | payload | published exe |
|---|---|---|
| WinForms, untrimmed | 209.8 MB, 223 files | 56.1 MB |
| Win32, trimmed | 21.1 MB, 51 files | **11.35 MB** |

The striking part is what the linker did to `Microsoft.Windows.SDK.NET` - the projection of the
entire Windows SDK, pulled in for about six WGC types. It went from **24.88 MB to 0.13 MB**.
Hand-writing the WGC interop, or moving it into a C++ shim, would have bought roughly nothing
once trimming was on; the linker does that job.

What remains is mostly not trimmable at all. The largest items are native: `coreclr.dll`
(4.4 MB), `clrjit.dll` (2.0 MB), the two GC flavours, and ~4.6 MB of debugger and crash-dump
support (`mscordaccore`, `mscordbi`, `DiaSymReader`). `System.Private.CoreLib` is down from
15.28 MB to 2.47 MB, and this app's own code is 0.14 MB. Getting materially below ~11 MB means
NativeAOT, which is blocked by the built-in COM interop this app relies on throughout - that
would need every `ComImport` interface converted to source-generated COM first.

## Things established by measurement, not assumption

These are load-bearing. `tools/bench.sh` reproduces them.

**Pipeline**

1. **A dshow audio input must precede the ddagrab input.** (The `{audio}` pipe opens at once
   and goes after it.) FFmpeg opens inputs in order and
   the dshow device takes ~1.6s; with ddagrab first its clock runs during that window and
   frames are lost. Over 6s at 1080p60: 257 frames (43 fps) with ddagrab first, 358 (60 fps)
   with audio first. `-fps_mode cfr` fixes it independently; the profiles use both.
2. **No `format=nv12` after `hwdownload`.** AMF accepts BGRA and converts on the GPU:
   0.16 core versus 0.46 at 1080p60, and it retains more detail at the same QP.
3. **`setparams` must come before the encoder.** AMF otherwise tags output
   `colour_space=gbr` and players guess the matrix wrong. Output-side `-colorspace` and the
   `h264_metadata` bsf both fail to correct it.
4. **Window rects come from `DWMWA_EXTENDED_FRAME_BOUNDS`.** `GetWindowRect` includes an 8px
   invisible resize border per side, which would be recorded as a transparent margin.
5. **HEVC in MP4 needs `-tag:v hvc1`** or QuickTime and Safari refuse it. That tag is wrong
   for H.264, hence `finalize_overrides`.

14. **WGC beats ddagrab under GPU load, and by a lot.** Path of Exile 2 at 3440x1440, same
    scene, same encoder settings: ddagrab put **47.8 fps** in the file against a requested 60;
    WGC with NV12 conversion and the rate cap put **58.2 fps** in the file with **zero dropped
    frames**, while the game was presenting ~140/s. Desktop Duplication is limited by
    compositor scheduling, which a game pinning the 3D engine starves; WGC is not.
15. **NV12 conversion belongs on the GPU, not in swscale.** Note 2 below rejects
    `format=nv12` *after `hwdownload`*, where the conversion is a CPU cost on a full-size BGRA
    frame that has already crossed the bus. `VideoProcessorBlt` converts before the readback,
    which is the opposite trade: it halves the bus cost and spends nothing on the CPU. Both
    notes are correct; the difference is which side of the bus the conversion happens on.
16. **The video processor's colour space must be stated.** Left alone the driver defaults are
    commonly studio-range BT.601, which disagrees with the `range=pc` tag `setparams` writes
    and shows up as washed-out or crushed levels. Set full-range BT.709 explicitly.

17. **cqp22 is wasted at 3440x1440.** Measured on 15s of Path of Exile 2 at 3440x1440x60,
    VMAF against a CFR master cut from a real recording:

    | QP | VMAF | 1% low | per 30s |
    |---|---|---|---|
    | 22 | 99.4 | 94.1 | 235 MB |
    | 24 | 98.2 | 92.6 | 178 MB |
    | **26** | **96.4** | **90.6** | **138 MB** |
    | 28 | 92.7 | 86.9 | 101 MB |
    | 30 | 88.9 | 83.2 | 78 MB |
    | 32 | 84.3 | 78.9 | 59 MB |

    qp22 spends 70% more bytes than qp26 for 3 VMAF points nobody can see. qp26 is the knee
    and is now the `wgc` default.
19. **Content dominates QP, so never compare two different recordings.** Three live clips at
    the same qp26 measured 110, 147 and 152 MB per 30s - a 38% spread from scene alone, wider
    than the gap between two QP settings. Judged that way, qp30 once looked 3% smaller than
    qp26, which is nonsense. Encoded from an identical source it is **48% smaller**, matching
    the sweep above. Any encoder comparison has to hold the content fixed; live A/B does not.
    In practice expect 110-150 MB per 30s on `wgc` and 55-80 on `wgc_small`, depending
    entirely on what is on screen.
20. **AMF preanalysis does nothing under CQP.** AMD's own tuning guide recommends
    `-preanalysis 1 -pa_taq_mode 2` with CAQ, so it was measured: at qp26, 72.18 MB against
    72.16 MB plain, VMAF 96.37 against 96.37 - identical to two decimals, and the same null
    result at qp28. The PA parameters need a rate control mode that adapts bitrate; under CQP
    they are silently ignored. Do not add them.
21. **VMAF against a VFR reference is meaningless.** The first attempt scored qp24 at VMAF 72
    with a 1% low of 3.2, because wallclock timestamps left the two streams frame-misaligned.
    Always build a CFR master first and encode the comparisons from that.

22. **`-usage high_quality` is still wrong even though AMD recommends it.** Their guide targets
    offline transcoding. See note 7: a 19x throughput collapse, unusable for live capture.
**Encoder**

6. **HEVC beats H.264 on both axes here** — smaller *and* faster (384 vs 199 fps in the
   harness; 59.3 vs 57.0 fps live at 3440×1440). −21% at equal VMAF. It is the default.
7. **`-usage high_quality` is a trap**: 9 fps at 1080p versus 177 for `transcoding`, a 19×
   collapse. Never use it.
8. **QVBR is worse on every axis**: VMAF 87.1 at 31.0 MB where H.264 cqp28 gets VMAF 91.8 at
   29.8 MB, and it runs at 83 fps. Since VBAQ requires a non-CQP mode, VBAQ is unusable in
   practice. CQP only.
9. **B-frames are not worth it**: −2 to −6% at equal quality for a third of the throughput.
   And `-qp_b` defaults to `auto`, which resolves to roughly 22 regardless of `qp_i`, so at
   qp26 the B-frames cost more than the P-frames and the file *doubled* (73.2 MB vs 35.3 with
   `-qp_b 26`). If you ever enable `-bf`, always pin `-qp_b`. `hevc_amf` rejects B-frames on
   this hardware anyway, and rejects QVBR outright (`Init() failed with error 4`).
10. **Half resolution is a bad trade**, contrary to how OBS was configured here. 1920×1080 →
    960×540 scored VMAF 81.1 with a 1% low of 58.4, while full-res x264 medium crf24 was
    *smaller* (19.3 vs 22.1 MB) at VMAF 93.1. Raise the QP or drag a tighter region instead.
11. **`-g 120` costs +2.5%** with VMAF unchanged. Keyframes every 2s are effectively free.
12. **Denoise does not help this content** (2.49 → 2.44 MB); it is not noise-limited.
13. **x265 is not worth it here**: x265 `fast` reaches VMAF 94 at 18.9 MB but needs ~8.7
    cores, where x264 `slow` gets 19.5 MB on ~5.8. x264 dominates the CPU/size trade.

One `hwdownload` per frame is unavoidable on this FFmpeg build: `h264_amf` rejects ddagrab's
d3d11 BGRA texture (`SubmitInput` error 18) and `scale_d3d11` fails to configure on every
variant. A build where `scale_d3d11` works would remove ~0.1 core and ~500 MB/s of PCIe at
1080p. Capture, colour conversion and encode are all on the GPU regardless.

## Licence

MIT - see [LICENSE](LICENSE).

## Build

```
dotnet build                     # debug
dotnet publish -c Release        # single self-contained, trimmed exe, ~11 MB
```

Requires the .NET 10 SDK. Only `recorder.exe` needs copying - it writes its own config, and
nothing needs installing on the target machine, not even a .NET runtime.

The publish is trimmed, and trimming here is not free of consequences. Two things in this app
are invisible to the linker - the COM interop (DXGI, WGC, the folder dialog) and YamlDotNet's
reflection over the config classes - and both were silently broken by the first trimmed build
in ways that still compiled and still started. `ILLink.Descriptors.xml` is what roots them;
read it before changing any trimming setting.

**After touching trimming, or updating YamlDotNet, Vortice or the Windows SDK projection, run
both of these.** They are the actual regression test:

```
recorder --check                 # prints "via dxgi" and the profile list only if COM
                                 # interop and the YAML reflection both survived
recorder --record-monitor 0 --seconds 6
                                 # exercises WGC, the GPU NV12 converter, the HUD,
                                 # the FFmpeg pipe and the remux, end to end
```

## Start at login

Tray menu, **Start with Windows** - a per-user `Run` key, no elevation needed to set.

The catch is that nothing started from `Run` is elevated, so the hotkey will not fire while an
elevated window has focus. If you need that, use Task Scheduler instead: trigger "At log on",
action `recorder.exe`, and tick **Run with highest privileges**.

## Known limits

- The capture rectangle is fixed at start. Moving or resizing the window mid-recording does
  not follow it. On the `wgc` backend a *window* selection does follow the window, because the
  window itself is the capture target, but its size is still fixed at start — resizing it
  leaves stale edges, counted as "size mismatches" in the log.
- A capture that cannot keep up drops frames rather than falling behind. On `wgc` the count is
  in the log; on `ddagrab` FFmpeg cannot see its own duplication, so only the real-rate line
  reveals it.
- `capture.scale` below 1.0 is a real quality loss. Upscaling on playback hides the resample,
  it does not undo it, and small text goes first. It is the last resort, after NV12.
- A region cannot span two displays; it is clamped to the display where the drag began.
- No pause. Stop and start again.
- The HUD cannot show over a fullscreen-exclusive game, and does not open at all on Windows
  builds older than 10 2004, where it could not be hidden from the capture.
- A recording stops by itself if the captured window closes, if the output drive falls below
  `output.min_free_gb`, or after `output.max_minutes`. Each says why in the log and a balloon,
  and finalises the file the same way a manual stop does.
- The selector shows a frozen screenshot, so a fullscreen exclusive game may appear black in
  the overlay preview, and in a screenshot of a dragged region, which is cut from that same
  frozen image. The recording is unaffected; for a screenshot, click the game's window instead,
  which is captured live.
- Only classic Win32 menus are recognised as menus for a click. Others, such as the newer
  Windows 11 Explorer context menu, may not be; drag a region around them instead - that comes
  from the frozen screen too, so the menu is still in it.
