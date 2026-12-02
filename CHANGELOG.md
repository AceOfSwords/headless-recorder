# Changelog

What changed in each release, written for the people using it. Each section becomes the
notes of its GitHub release.

New changes go under **Unreleased**. To release, rename that heading to the new version and
date, like `## 0.2.0 - 2026-12-20`, commit, and push a matching tag (`v0.2.0`). The steps are
in [docs/engineering.md](docs/engineering.md#releasing).

## Unreleased

- The log now says when the recorder was closed from the tray menu, when it exited, and the
  error if it ever crashes. Before, a run that was simply closed looked the same as a crash.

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
