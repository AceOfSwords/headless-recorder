using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Recorder;

internal sealed class SelectorResult
{
    public bool Cancelled { get; set; } = true;
    public Rectangle VirtualRect { get; set; }
    public string WindowTitle { get; set; } = string.Empty;
    public string Mode { get; set; } = "region";

    /// <summary>
    /// Set only when a whole window was picked. The WGC backend captures the window itself
    /// rather than the screen region it occupies; ddagrab has no use for it.
    /// </summary>
    public IntPtr Hwnd { get; set; }
}

/// <summary>
/// Fullscreen selector. Hovering outlines the window under the cursor, a click takes that
/// window, a drag takes the rectangle. Click versus drag is decided by movement distance,
/// not by timing.
/// </summary>
internal sealed class SelectorOverlay : Form
{
    private readonly List<WindowInfo> _windows;
    private readonly Rectangle _virt;
    private readonly Bitmap _shot;
    private readonly SolidBrush _dimBrush;
    private readonly int _clickThreshold;
    private readonly bool _showLabel;

    private WindowInfo? _hover;
    private bool _pressed;
    private bool _dragging;
    private Point _anchor;
    private Point _cursor;
    private Rectangle _lastSel = Rectangle.Empty;
    private Rectangle _lastInvalidated = Rectangle.Empty;

    public SelectorResult Result { get; } = new();

    public SelectorOverlay(Config cfg, List<WindowInfo> windows)
    {
        _windows = windows;
        _virt = SystemInformation.VirtualScreen;
        _clickThreshold = Math.Max(0, cfg.Selector.ClickThresholdPx);
        _showLabel = cfg.Selector.ShowSizeLabel;

        double dim = Math.Clamp(cfg.Selector.Dim, 0.0, 0.9);
        _dimBrush = new SolidBrush(Color.FromArgb((int)(255 * dim), 0, 0, 0));

        // A frozen screenshot lets us draw full-opacity guides over a dimmed desktop. Using
        // Form.Opacity would fade the dashed border along with the background, making it faint.
        _shot = new Bitmap(_virt.Width, _virt.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(_shot))
            g.CopyFromScreen(_virt.Location, Point.Empty, _virt.Size, CopyPixelOperation.SourceCopy);

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;   // client coordinates must stay raw pixels
        Bounds = _virt;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.Black;
        Cursor = Cursors.Cross;
        KeyPreview = true;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                 | ControlStyles.UserPaint, true);
    }

    private Point ToVirtual(Point client) => new(client.X + _virt.X, client.Y + _virt.Y);
    private Rectangle ToClient(Rectangle v) => new(v.X - _virt.X, v.Y - _virt.Y, v.Width, v.Height);

    private Rectangle CurrentSelectionClient()
    {
        if (_dragging)
            return Rectangle.FromLTRB(
                Math.Min(_anchor.X, _cursor.X), Math.Min(_anchor.Y, _cursor.Y),
                Math.Max(_anchor.X, _cursor.X), Math.Max(_anchor.Y, _cursor.Y));

        if (_hover != null) return ToClient(_hover.Bounds);

        // Hovering bare desktop highlights the whole display under the cursor.
        var mon = Monitors.ForRect(new Rectangle(ToVirtual(_cursor), new Size(1, 1)));
        return ToClient(mon.Bounds);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (Win32.GetCursorPos(out var p)) _cursor = new Point(p.X - _virt.X, p.Y - _virt.Y);
        _hover = WindowList.HitTest(_windows, ToVirtual(_cursor));
        Activate();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var clip = e.ClipRectangle;
        g.DrawImage(_shot, clip, clip, GraphicsUnit.Pixel);
        g.FillRectangle(_dimBrush, clip);

        var sel = CurrentSelectionClient();
        if (sel.Width <= 0 || sel.Height <= 0) return;

        // The selected area is redrawn undimmed, which is what makes the target obvious.
        var bright = Rectangle.Intersect(sel, clip);
        if (bright.Width > 0 && bright.Height > 0)
            g.DrawImage(_shot, bright, bright, GraphicsUnit.Pixel);

        var outline = new Rectangle(sel.X, sel.Y,
                                    Math.Max(1, sel.Width - 1), Math.Max(1, sel.Height - 1));
        using (var back = new Pen(Color.FromArgb(180, 0, 0, 0), 3f))
            g.DrawRectangle(back, outline);
        using (var dash = new Pen(Color.White, 1.6f)
               { DashStyle = DashStyle.Dash, DashPattern = new[] { 6f, 4f } })
            g.DrawRectangle(dash, outline);

        if (_showLabel) DrawLabel(g, sel);
    }

    private void DrawLabel(Graphics g, Rectangle sel)
    {
        string text = $"{sel.Width} x {sel.Height}";
        if (!_dragging && _hover != null && _hover.Title.Length > 0)
        {
            var t = _hover.Title.Length > 48 ? _hover.Title[..48] + "..." : _hover.Title;
            text = t + "    " + text;
        }

        using var font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
        var size = g.MeasureString(text, font);
        const int pad = 7;
        int bw = (int)size.Width + pad * 2, bh = (int)size.Height + pad;

        int bx = sel.X;
        int by = sel.Y - bh - 6;
        if (by < 0) by = sel.Y + 6;                                  // no room above
        if (bx + bw > ClientSize.Width) bx = ClientSize.Width - bw;
        if (bx < 0) bx = 0;

        using var bg = new SolidBrush(Color.FromArgb(215, 18, 18, 18));
        g.FillRectangle(bg, bx, by, bw, bh);
        using var fg = new SolidBrush(Color.White);
        g.DrawString(text, font, fg, bx + pad, by + pad / 2f);
    }

    private void RefreshSelection()
    {
        var sel = CurrentSelectionClient();
        if (sel == _lastSel) return;
        _lastSel = sel;

        // Include room above the rect for the size label.
        var region = Rectangle.Union(Rectangle.Inflate(sel, 8, 8),
                                     new Rectangle(sel.X - 8, sel.Y - 44, Math.Max(1, sel.Width) + 16, 52));
        Invalidate(_lastInvalidated.IsEmpty ? region : Rectangle.Union(_lastInvalidated, region));
        _lastInvalidated = region;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _cursor = e.Location;

        // Only become a drag once the pointer actually travels, so press-and-hold keeps the
        // window highlight instead of collapsing to a zero-size rubber band.
        if (_pressed && !_dragging
            && (Math.Abs(e.X - _anchor.X) > _clickThreshold || Math.Abs(e.Y - _anchor.Y) > _clickThreshold))
            _dragging = true;

        if (!_pressed)
        {
            var hit = WindowList.HitTest(_windows, ToVirtual(e.Location));
            if (!ReferenceEquals(hit, _hover)) _hover = hit;
        }

        RefreshSelection();
        base.OnMouseMove(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _pressed = true;
            _anchor = e.Location;
            _cursor = e.Location;
        }
        else if (e.Button == MouseButtons.Right)
        {
            Cancel();
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || !_pressed)
        {
            base.OnMouseUp(e);
            return;
        }
        _pressed = false;

        if (_dragging)
        {
            _dragging = false;
            var rect = Rectangle.FromLTRB(
                Math.Min(_anchor.X, e.X), Math.Min(_anchor.Y, e.Y),
                Math.Max(_anchor.X, e.X), Math.Max(_anchor.Y, e.Y));

            var atAnchor = WindowList.HitTest(_windows, ToVirtual(_anchor));
            Result.Cancelled = false;
            Result.Mode = "region";
            Result.VirtualRect = new Rectangle(ToVirtual(rect.Location), rect.Size);
            Result.WindowTitle = atAnchor?.Title ?? string.Empty;
        }
        else
        {
            var hit = WindowList.HitTest(_windows, ToVirtual(e.Location));
            Result.Cancelled = false;
            if (hit != null)
            {
                Result.Mode = "window";
                Result.VirtualRect = hit.Bounds;
                Result.WindowTitle = hit.Title;
                Result.Hwnd = hit.Handle;
            }
            else
            {
                // Clicked bare desktop: take the whole display.
                var mon = Monitors.ForRect(new Rectangle(ToVirtual(e.Location), new Size(1, 1)));
                Result.Mode = "display";
                Result.VirtualRect = mon.Bounds;
                Result.WindowTitle = string.Empty;
            }
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Cancel();
        base.OnKeyDown(e);
    }

    private void Cancel()
    {
        Result.Cancelled = true;
        DialogResult = DialogResult.Cancel;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shot.Dispose();
            _dimBrush.Dispose();
        }
        base.Dispose(disposing);
    }
}
