# Engineering notes

How the recorder works and why it is built the way it is. The [README](../README.md) is the
user guide; this is the part for anyone changing the code or the profiles.

The numbers here were measured on an AMD RX 6950 XT at 3440x1440x60, mostly against Path of
Exile 2. They are written down because several of them are counter-intuitive and two of them
contradict AMD's own tuning guide. They will not carry over to other hardware: the NVIDIA,
Intel and CPU profiles are reasonable starting points, not measured results.

## Encoder selection

At startup every encoder the profiles name is tested with a real three-frame encode (the
`ffmpeg -encoders` list cannot tell you, it names every vendor whatever the hardware). If the
selected profile's encoder does not work on this PC, the recorder switches once to the first
profile in the file whose encoder does - `wgc_nvenc`, `wgc_qsv`, then `wgc_desktop` - and says so
in a notification.

## Profiles are raw FFmpeg argv

The FFmpeg command is not abstracted. `profiles:` holds raw argv with placeholders
(`{w} {h} {x} {y} {monitor} {fps}`) substituted at capture time. Codec, rate control,
filters, audio and container are config edits, never code changes.

## Capture backends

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

**`wgc_desktop` is 4:4:4, for sharp text.** Windows draws text with ClearType, which puts thin
coloured fringes on each letter's edges. 4:2:0, one colour sample per 2x2 block of pixels,
averages the fringes into a muddy, washed-out halo: a music player's track list stays sharp,
but its coloured text comes out grubby. `wgc_desktop` keeps a colour per pixel
(`-pix_fmt yuv444p`), so text comes out as it was on screen (measured in note 24). It encodes
on the CPU, which is why it is not the default: several cores are affordable on a desktop and
not under a game. It was the default until 0.1.0, as `wgc_x264`. The GPU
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

A few things to know when testing it:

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

## Measured profiles

Sizes and VMAF are per 30s of **3440x1440**60 Path of Exile 2 - the reference clip used
throughout these notes.

| Profile | Codec | Size | VMAF | Cost |
|---|---|---|---|---|
| `wgc` *(default)* | HEVC cqp26 via WGC | 138 MB | 96.4 | GPU + a pipe |
| `wgc_small` | HEVC cqp30 via WGC | 78 MB | 88.9 | GPU + a pipe |
| `wgc_desktop` | H.264 crf23 4:4:4 via WGC | - | - | several CPU cores + a pipe |
| `ddagrab_fallback` | HEVC cqp26 via ddagrab | - | - | GPU; drops frames under load |

These rows were measured with flat QP and keyframes every 2s. The AMD profiles now use a
keyframe QP two lower and keyframes every 4s, which is smaller and better at once (note 23);
on that note's clip `wgc` comes to 25.8 MB per 20s at VMAF 93.7, `wgc_small` to 13.6 MB at 88.2
and `wgc_desktop` to 19.0 MB at 89.9.

`ddagrab_fallback` is not a quality choice. It exists because Desktop Duplication is the only
capture path available below Windows 10 2004 (19041), and because it is the control experiment:
ffmpeg captures by itself there, so none of this app's capture code is involved. Footage wrong
under `wgc` and right under the fallback means the bug is ours. Its encoder settings are
identical to `wgc` on purpose, so capture method is the only variable.

## The HUD is not in the recording

`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` makes DWM
omit the window from every capture path while leaving it on screen. If that call fails the HUD
does not open at all - a readout burned into the footage is worse than no readout. Needs
Windows 10 2004 (19041) or newer. Verified by recording the display the HUD was drawn on and
checking its exact rectangle in the output: 0.0% of the marker colour present.

## Stopping, crashes and state

Recording goes to MKV and is losslessly remuxed to MP4 after a clean stop, so a crash or
forced kill still leaves a playable file. Stopping writes `q` to FFmpeg's stdin so the
encoder flushes and the container is finalised; killing is a fallback only, and the log says
when it happened.

State is an explicit machine (Idle → Selecting → Starting → Recording → Stopping), never
"is the process alive". If FFmpeg dies mid-recording you get the two low error knocks, a balloon, and
the argv plus stderr tail in `%LOCALAPPDATA%\headless-recorder\headless-recorder.log`.


## System audio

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

Configs written before this used the `virtual-audio-capturer` DirectShow device from
screen-capture-recorder, and still work. For those only, the tray offers to install it if it
is missing (a pinned, checksum-verified 58 MB installer, an admin prompt, an unsigned-publisher
warning). Deleting an old `headless-recorder.yaml` to get the current profiles is worth it.

## No UI framework, and a trimmed binary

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

These are load-bearing. The encoder notes (6-13) come from `tools/bench.sh`, a codec comparison
on a recorded clip, and it reproduces them. The pipeline notes were measured live on this machine
(captures, frame counts, a QP sweep) and have no script behind them.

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
    and is the QP the `wgc` profile uses.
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

Notes 23-25 come from `tools/bench.sh` against two lossless **4:4:4** references at
3440x1440x60, 20s each: a PoE2 town scene with item tooltips open, and a desktop with
syntax-coloured code in an editor (ClearType). `text_c_db` is chroma SSIM inside a rectangle
of text only, in dB; VMAF cannot see colour at all.

23. **Fewer, better keyframes: `-qp_i` two below `-qp_p`, and `-g 240`.** Each alone helps;
    together they are smaller and better at once, at every QP tried:

    | clip, QP | flat, `-g 120` | `-qp_i -2`, `-g 240` |
    |---|---|---|
    | PoE2, 26 | 27.55 MB, VMAF 93.30 | 25.84 MB, VMAF 93.73 |
    | PoE2, 30 | 14.72 MB, VMAF 87.49 | 13.56 MB, VMAF 88.19 |
    | desktop, 26 | 5.75 MB, VMAF 95.93 | 4.43 MB, VMAF 96.31 |

    `-g 240` alone was 5-9% smaller at equal VMAF on PoE2 and ~26% on the desktop, where
    almost every bit is spent on keyframes. This supersedes note 11 at this resolution. The
    cost is seeking and cutting in 4s steps.
24. **4:4:4 is worth it for ClearType text, and only 4:4:4 is.** On the desktop clip's text,
    `text_c_db` for every 4:2:0 encode stopped at ~11.1 however many bits it got (VBAQ at
    22 MB reached 11.1; the tuned `wgc` scores 10.1 at 4.4 MB). x264 4:4:4 crf23 scored 14.6,
    and x264 4:2:0 at the same crf 10.0 - so the gain is all subsampling, none of it x264.
    Visible at 4x zoom as darkened, blotchy orange keywords and a coloured haze on grey text.
    On PoE2's tooltips the same comparison could not be seen: the game's UI font is not
    ClearType. Hence `wgc` for games and the default, `wgc_desktop` for text on the desktop.
25. **What did not help.** `qvbr` and `hqvbr` encode at ~50-60 fps on 720p (cqp ~600) - far too
    slow live at 3440x1440. Preanalysis fails `Init()` under `hqvbr` and never finished under
    `vbr_peak`. VBAQ under `vbr_peak` is ~10% larger than CQP at equal VMAF. `-bf` is accepted
    by `hevc_amf` on RDNA2 but ignored (byte-identical output). `pixel_format: bgra`, letting
    AMF convert, gave the worst chroma of all on both clips, and on a still of the desktop it
    also lost luma badly (27.7 dB against 42.7 for nv12), which looks like a levels or matrix
    mismatch inside AMF; `ddagrab_fallback` goes that way and has not been looked at.

26. **The colour converter is our own shader** (`capture.converter: compute`). A still of
    syntax-coloured code was shown fullscreen, captured losslessly with ddagrab as the
    reference, then recorded by the recorder at QP 10, where the encoder hides nothing, and
    the text area scored by chroma SSIM:

    | Halving the colour with | chroma dB |
    |---|---|
    | AMD `ID3D11VideoProcessor` (the old path, `converter: video`) | 9.85 |
    | ffmpeg nearest-neighbour | 9.92 |
    | ffmpeg bilinear / bicubic / lanczos | 10.37 / 10.93 / 11.05 |
    | ffmpeg area (2x2 average) | 11.10 |
    | **our compute shader (2x2 average)** | **11.10** |

    So the driver keeps one pixel of each 2x2 block and drops three, and the shader recovers
    the whole 1.25 dB; luma is identical (42.7 dB) on both. After encoding at the default QP
    the gain is smaller, about 0.4 dB on the desktop clip and 0.7 dB in PoE2, and visible
    only zoomed in on coloured text: 11.1 dB is the 4:2:0 ceiling, and past it only
    `wgc_desktop` helps. At `scale: 0.5` the shader's luma is 37.0 dB against an area-scaled
    reference where the video processor's is 12.0, so its scaler is shifted or soft as well.
    The cost is one dispatch on the 3D engine instead of the video engine, and in game it is
    nothing measurable. PoE2, 3440x1440, uncapped and GPU-bound, standing in a busy town,
    PresentMon over 3 rounds x 60 s per condition in rotated order:

    | | avg fps | 1% low | game GPU ms/frame | recorder drops |
    |---|---|---|---|---|
    | not recording | 140.1 | 109.6 | 7.06 | - |
    | `converter: video` | 129.1 | 112.4 | 7.19 | 0 |
    | `converter: compute` | 129.0 | 109.5 | 7.20 | 0 |

    Video and compute are within run-to-run noise of each other (single runs spread
    128.5-130.0 fps); the 1% gap is one cold first-round run (103.7), and rounds 2-3 alone
    give 112.8 against 112.4. Recording itself costs ~8% fps when the GPU has no headroom,
    with the game's GPU time up only 2% and Independent Flip kept throughout, so the cost
    is the capture and encode alongside the game, not the converter and not the readout.

    A blind follow-up in real map combat (30 s pieces rotating the three conditions, readout
    off, 3 pieces each, unfocused stretches removed) is noisier but agrees: 0 frames dropped
    in every recorded piece (59.6-59.9 fps written), compute 84.1 avg / 55.8 1% low against
    video 73.8 / 49.0 and not recording 101.8 / 52.6. Lows and stutter spikes are no worse
    while recording; the average-fps cost of recording looks larger in combat than in town
    (every recorded piece was below every unrecorded one), but three pieces of different
    fights cannot size it.

27. **GPU encoders get at least 640x360.** AMD's encoders reject small frames: on an
    RX 9070 XT, AV1 failed at 182x122 (528x210 worked) and HEVC at 320x240 and 256x256
    (`Init() failed with error 5`), and on the RX 6950 XT here a 128x128 HEVC test frame
    hung the GPU until Windows reset the driver. So a selection smaller than 640x360, for a
    profile using `_amf`, `_nvenc` or `_qsv`, is centred in a black frame that size by the
    converter, rather than recording more of the screen around it, which could show
    something private and is impossible for a captured window. The same limit is why the
    profile check (`Ffmpeg.DryRun`) now encodes 1280x720 in the format a recording sends:
    at 320x240 in bgra it failed `wgc` on the RX 9070 XT, so 0.2.0 started there with a
    config error. Do not probe the limits on a real card; a hung driver is not an error
    message. `--record-monitor 0 --region x,y,w,h` records a small region for testing.

**Encoder**

6. **HEVC beats H.264 on both axes here** — smaller *and* faster (384 vs 199 fps in the
   harness; 59.3 vs 57.0 fps live at 3440×1440). −21% at equal VMAF. It is the default on AMD (`wgc`).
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

## Trimming

The publish is trimmed, and trimming here is not free of consequences. Two things in this app
are invisible to the linker - the COM interop (DXGI, WGC, the folder dialog) and YamlDotNet's
reflection over the config classes - and both were silently broken by the first trimmed build
in ways that still compiled and still started. `ILLink.Descriptors.xml` is what roots them;
read it before changing any trimming setting.

**After touching trimming, or updating YamlDotNet, Vortice or the Windows SDK projection, run
both of these.** They are the actual regression test:

```
headless-recorder --check                 # prints "via dxgi" and the profile list only if COM
                                 # interop and the YAML reflection both survived
headless-recorder --record-monitor 0 --seconds 6
                                 # exercises WGC, the GPU NV12 converter, the HUD,
                                 # the FFmpeg pipe and the remux, end to end
```

## Releasing

Releases are built by GitHub, not on anyone's PC: pushing a tag runs
`.github/workflows/release.yml`, which builds the exe from that commit and publishes it on the
Releases page. The tag is the only place the version is written. The workflow passes it to the
build, so the exe's file properties, `--check`, `--help` and the first line of each run in the
log all say which release it is. A local build says `0.0.0-dev`.

1. In `CHANGELOG.md`, rename `## Unreleased` to the new version and today's date, like
   `## 0.2.0 - 2026-12-20`, and add a new, empty `## Unreleased` above it.
2. Commit, then tag and push:

   ```
   git tag v0.2.0
   git push origin main v0.2.0
   ```

3. Watch it under the repository's **Actions** tab; it takes a few minutes. The release appears
   on the **Releases** page with the exe attached.

The workflow refuses to release a tag that has no section in `CHANGELOG.md`, or an empty one,
so the notes cannot be forgotten. A tag with a suffix, like `v0.2.0-beta.1`, is published as a
pre-release, which the Releases page does not offer as the latest version.

To redo a failed release, delete the tag on both sides (`git tag -d v0.2.0` and
`git push origin :refs/tags/v0.2.0`), plus the release on GitHub if one was created, fix the
problem, and tag again.

The trimming checks above are not part of the workflow: GitHub's build machines have no
display to record. Run them on a real PC before tagging, after any change to trimming or to the
packages.
