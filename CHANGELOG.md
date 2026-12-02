# Changelog

What changed in each release, written for the people using it. Each section becomes the
notes of its GitHub release.

New changes go under **Unreleased**. To release, rename that heading to the new version and
date, like `## 0.2.0 - 2026-12-20`, commit, and push a matching tag (`v0.2.0`). The steps are
in [docs/engineering.md](docs/engineering.md#releasing).

## Unreleased

## 0.2.1 - 2026-12-02

- On AMD RX 9000 cards, 0.2.0 started with a config error for the default profile, `wgc`,
  although the card records with it fine. The startup check of the profile was testing a
  frame too small for these cards; it now tests a realistic one.
- Recording a very small region with a graphics-card profile no longer fails (or, on some
  AMD cards, makes the driver reset). A selection smaller than 640x360 is recorded centred in
  a black frame that size, which these encoders need; nothing outside the selection is
  recorded.
- `--record-monitor` takes `--region x,y,w,h` to record part of a display from the command
  line.

## 0.2.0 - 2026-12-02

- The default profile is now `wgc`, the AMD graphics-card encoder, which costs a game almost
  nothing. The old default, x264 in full colour on the CPU, is now called `wgc_desktop`: use
  it for code, terminals and other coloured text that must stay exact. On a PC without an AMD
  card the recorder still picks the first profile that works.
- `wgc` and `wgc_small` make files about 15% smaller in games and 25-30% smaller on the
  desktop, at the same or better quality, by spacing keyframes 4 seconds apart and making each
  one sharper. Seeking and cutting now snap to 4-second steps.
- Coloured text in `wgc` recordings is cleaner: the recorder now converts colour with its own
  GPU shader, which blends each 2x2 block of pixels where the graphics driver dropped three of
  the four. It costs games nothing measurable. `capture: converter: video` in the config
  brings back the old way.
- New profile `wgc_av1`, for AMD RX 7000 and 9000 cards, which can encode AV1. Its settings
  are a cautious first guess that has not been checked on such a card yet. Other cards show
  it greyed out.
- The log now says when the recorder was closed from the tray menu, when it exited, and the
  error if it ever crashes. Before, a run that was simply closed looked the same as a crash.
- An existing `headless-recorder.yaml` keeps its own profiles and settings, so none of the
  profile changes above reach it by themselves. To get them, delete it (it is recreated with
  the defaults, and asks for the recordings folder again) or copy the profiles across.

## 0.1.0 - 2026-12-02

The first release.

- Record a window, a region or a whole display to MP4: press **Ctrl+Shift+5**, click or drag,
  and press it again to stop. **Ctrl+Shift+7/8/9** record a whole monitor at once, with no
  selection screen, for games in exclusive fullscreen.
- System audio is recorded with the video. No add-on or virtual audio device needed.
- Screenshots to the clipboard, optionally saved as PNG too: **Ctrl+Shift+4** to select (open
  menus can be captured), **Ctrl+Shift+1** for every display, **Ctrl+Shift+2** for the
  focused window.
- A screenshot is the screen as it was when you pressed the keys, so switching windows straight
  after clicking does not change it. With **Show cursor** on, the pointer is drawn where it was
  at that moment.
- Hotkeys still work in games that block them, and **Restart as administrator** covers games
  that run as administrator.
- Runs from a single exe with no install and no .NET runtime. Offers to download FFmpeg on
  first run.
