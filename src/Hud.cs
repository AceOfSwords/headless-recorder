using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// A small always-on-top readout of what the capture is actually doing, shown only while
/// recording.
///
/// WHY IT IS NOT IN THE RECORDING. SetWindowDisplayAffinity with WDA_EXCLUDEFROMCAPTURE makes
/// DWM omit the window from every capture path - WGC, Desktop Duplication, PrintWindow - while
/// leaving it on the physical screen. If that call fails the HUD does NOT open: a readout that
/// burns itself into the footage is worse than no readout, so this is a hard requirement
/// rather than a nice-to-have. The API needs Windows 10 2004 (19041).
///
/// The window never takes focus and never takes a click: WS_EX_NOACTIVATE keeps it out of the
/// activation chain and WS_EX_TRANSPARENT passes the mouse straight through to the game
/// underneath. Neither is optional - stealing a click mid-fight would be unforgivable in a
/// tool whose entire job is to stay out of the way.
/// </summary>
internal sealed class Hud : Form
{
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 500 };
    private readonly Func<HudState> _read;
    private HudState _state;
    private readonly HudCfg _cfg;

    // Two rows: what you glance at, and what you only read if the first row looks wrong.
    private static readonly Font PrimaryFont = new("Consolas", 11f, FontStyle.Bold);
    private static readonly Font SecondaryFont = new("Consolas", 8.25f, FontStyle.Regular);

    public Hud(HudCfg cfg, Func<HudState> read)
    {
        _cfg = cfg;
        _read = read;
        _state = read();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        Opacity = Math.Clamp(cfg.Opacity, 0.1, 1.0);
        DoubleBuffered = true;
        Size = new Size(cfg.Width, 46);

        _tick.Tick += (_, _) =>
        {
            _state = _read();
            Invalidate();
        };
    }

    /// <summary>
    /// WS_EX_NOACTIVATE and WS_EX_TRANSPARENT must be set through CreateParams, before the
    /// handle exists. Applying them afterwards leaves a window that has already entered the
    /// activation chain once, which is visible as a focus flicker in the game.
    /// </summary>
    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_LAYERED = 0x00080000;
            const int WS_EX_TRANSPARENT = 0x00000020;
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int WS_EX_TOOLWINDOW = 0x00000080;

            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    /// <summary>
    /// Shows the HUD only if it can be hidden from capture. Returns null when it cannot, and
    /// the caller simply goes without - see the class note on why this is not negotiable.
    /// </summary>
    public static Hud? TryShow(HudCfg cfg, Rectangle targetBounds, Func<HudState> read)
    {
        if (!cfg.Enabled) return null;

        Hud? hud = null;
        try
        {
            hud = new Hud(cfg, read);
            _ = hud.Handle;   // force creation; the affinity call needs a real HWND

            if (!Win32.SetWindowDisplayAffinity(hud.Handle, Win32.WDA_EXCLUDEFROMCAPTURE))
            {
                int err = Marshal.GetLastWin32Error();
                Log.Write($"hud: cannot exclude the overlay from capture (error {err}); " +
                          "not showing it rather than recording it");
                hud.Dispose();
                return null;
            }

            hud.PlaceNear(targetBounds);
            hud.Show();
            hud._tick.Start();
            return hud;
        }
        catch (Exception ex)
        {
            Log.Write("hud: could not start: " + ex.Message);
            try { hud?.Dispose(); } catch { }
            return null;
        }
    }

    /// <summary>
    /// Sits just inside the chosen corner of the captured area, so it is where you are already
    /// looking rather than on some other display.
    /// </summary>
    private void PlaceNear(Rectangle bounds)
    {
        if (bounds.Width < 64 || bounds.Height < 64)
            bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

        const int pad = 12;
        var corner = _cfg.Corner ?? string.Empty;

        int x;
        if (corner.Contains("left", StringComparison.OrdinalIgnoreCase))
            x = bounds.Left + pad;
        else if (corner.Contains("right", StringComparison.OrdinalIgnoreCase))
            x = bounds.Right - Width - pad;
        else
            x = bounds.Left + (bounds.Width - Width) / 2;   // centred, the default

        int y = corner.Contains("bottom", StringComparison.OrdinalIgnoreCase)
            ? bounds.Bottom - Height - pad
            : bounds.Top + pad;

        Location = new Point(x, y);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Black);

        // Red dot, then two rows. The dot is the only thing that has to read at a glance while
        // something else has your attention; the top row is what you check; the dim bottom row
        // is context you only need when the top row looks wrong.
        var dot = new Rectangle(10, Height / 2 - 5, 10, 10);
        using (var b = new SolidBrush(_state.Alert ? Color.FromArgb(255, 200, 60)
                                                   : Color.FromArgb(225, 60, 55)))
            g.FillEllipse(b, dot);

        using var primary = new SolidBrush(_state.Alert ? Color.FromArgb(255, 210, 90)
                                                        : Color.FromArgb(238, 238, 238));
        using var secondary = new SolidBrush(Color.FromArgb(150, 150, 150));

        g.DrawString(_state.Primary, PrimaryFont, primary, 28, 5);
        g.DrawString(_state.Secondary, SecondaryFont, secondary, 29, 26);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tick.Stop();
            _tick.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// What the HUD shows. Primary is the row you glance at, Secondary the dim row you read only
/// when something looks wrong. Alert flips the colour when frames are being lost.
/// </summary>
internal readonly record struct HudState(string Primary, string Secondary, bool Alert);
