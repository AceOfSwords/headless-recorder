using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>A captured image: tightly packed BGRA rows, top row first.</summary>
internal sealed record Shot(byte[] Bgra, int Width, int Height);

/// <summary>
/// Live captures, through the same Windows.Graphics.Capture path the recordings use - which
/// is the point: a window is captured as THAT WINDOW, even where something else is on top of
/// it, rather than whatever happens to be on screen in its rectangle. Only a window, or what a
/// hotkey takes the moment it is pressed, comes through here. Everything else picked in the
/// selector is cropped from the FrozenScreen, because by the time a selection is finished the
/// screen may already show something else.
///
/// The cursor is never WGC's. It is drawn in afterwards from a <see cref="CursorSnapshot"/>, so
/// it is where the pointer was at the press, and it does not depend on WGC's cursor option.
/// </summary>
internal static class Screenshot
{
    /// <summary>
    /// Takes one frame. Blocking - call it off the UI thread. WGC hands over the current image
    /// as soon as the session starts, so this is normally well under 100 ms; the timeout is for
    /// a target that never presents (a minimised window, for one).
    /// </summary>
    public static Shot Grab(CaptureTarget t, int timeoutMs = 3000)
    {
        // bgra, native scale, no rate limit, and no even-size alignment: that rounding exists
        // for 4:2:0 video and would only shave a pixel off an odd-sized window here.
        using var cap = WgcCapture.Create(t, drawMouse: false, wantNv12: false, scale: 1.0, targetFps: 0,
                                          alignEven: false);
        var sink = new FirstFrameSink(cap.FrameBytes);
        cap.Start(sink);
        try
        {
            if (!sink.Done.Wait(timeoutMs))
                throw new TimeoutException("the capture produced no image (is the window minimised?)");
            return new Shot(sink.Frame!, cap.Width, cap.Height);
        }
        finally
        {
            cap.StopAndClosePipe(drainTimeoutMs: 200);
        }
    }

    /// <summary>The whole of one display, without the even-size rounding video needs.</summary>
    public static CaptureTarget DisplayTarget(MonitorTarget m, string title = "") =>
        new(m.OutputIndex, new Rectangle(0, 0, m.Bounds.Width, m.Bounds.Height), title, "display");

    /// <summary>
    /// Every display on one image, laid out as in Display Settings; a gap left by displays of
    /// different sizes is black. They are captured side by side rather than one after another,
    /// so they all show the same moment. <paramref name="bounds"/> is where the image sits on
    /// the virtual desktop.
    /// </summary>
    public static Shot GrabAll(IReadOnlyList<MonitorTarget> monitors, out Rectangle bounds)
    {
        if (monitors.Count == 0) throw new InvalidOperationException("no displays found");
        bounds = monitors.Select(m => m.Bounds).Aggregate(Rectangle.Union);
        if (monitors.Count == 1) return Grab(DisplayTarget(monitors[0]));

        var grabs = monitors.Select(m => Task.Run(() => Grab(DisplayTarget(m)))).ToArray();
        try { Task.WaitAll(grabs); }
        catch (AggregateException ae) { throw ae.InnerExceptions[0]; }

        int w = bounds.Width, h = bounds.Height;
        var all = new byte[w * h * 4];
        for (int i = 0; i < monitors.Count; i++)
        {
            var shot = grabs[i].Result;
            int ox = monitors[i].Bounds.X - bounds.X, oy = monitors[i].Bounds.Y - bounds.Y;
            int cw = Math.Min(shot.Width, w - ox), ch = Math.Min(shot.Height, h - oy);
            for (int y = 0; y < ch; y++)
                Buffer.BlockCopy(shot.Bgra, y * shot.Width * 4, all, ((oy + y) * w + ox) * 4, cw * 4);
        }
        return new Shot(all, w, h);
    }

    /// <summary>
    /// The capture writes whole frames into a Stream, as it does into ffmpeg's stdin. This one
    /// keeps the first complete frame and ignores the rest.
    /// </summary>
    private sealed class FirstFrameSink(int frameBytes) : Stream
    {
        public ManualResetEventSlim Done { get; } = new(false);
        public byte[]? Frame { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Done.IsSet || count != frameBytes) return;
            Frame = buffer.AsSpan(offset, count).ToArray();
            Done.Set();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
/// The mouse pointer at one moment - the hotkey press - kept to be drawn into a screenshot
/// afterwards. The press is where the user was pointing; by the time a selection is finished
/// the pointer sits on its corner, mostly outside the image. The shape is copied, so it
/// survives the program that owned it changing or freeing it in the meantime.
/// </summary>
internal sealed class CursorSnapshot : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize, flags;
        public IntPtr hCursor;
        public Win32.POINT pt;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out Native.ICONINFO ii);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, uint step,
                                          IntPtr brush, uint flags);

    private const int CURSOR_SHOWING = 1;
    private const uint DI_NORMAL = 3;

    private IntPtr _icon;

    /// <summary>Where the pointer image's top-left corner was, in virtual-desktop pixels.</summary>
    private readonly Point _at;

    private CursorSnapshot(IntPtr icon, Point at) { _icon = icon; _at = at; }

    /// <summary>The pointer as it is now; null when it is hidden, as games often keep it.</summary>
    public static CursorSnapshot? Take()
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
            return null;
        IntPtr icon = CopyIcon(ci.hCursor);
        if (icon == IntPtr.Zero) return null;

        int hx = 0, hy = 0;
        if (GetIconInfo(icon, out var ii))
        {
            hx = ii.xHotspot;
            hy = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
        }
        return new CursorSnapshot(icon, new Point(ci.pt.X - hx, ci.pt.Y - hy));
    }

    /// <summary>
    /// Draws the pointer into <paramref name="shot"/>, whose top-left corner was at
    /// <paramref name="origin"/> on the virtual desktop. A pointer outside the image is
    /// clipped away. Any thread.
    /// </summary>
    public void DrawOnto(Shot shot, Point origin)
    {
        int x = _at.X - origin.X, y = _at.Y - origin.Y;
        // A pointer is at most 256 px square; one wholly outside the image has nothing to draw.
        if (_icon == IntPtr.Zero || x >= shot.Width || y >= shot.Height || x <= -256 || y <= -256) return;

        var header = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = shot.Width,
            biHeight = -shot.Height,   // top-down, as Shot is
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Native.BI_RGB,
        };
        IntPtr dc = Native.CreateCompatibleDC(IntPtr.Zero);
        IntPtr dib = Native.CreateDIBSection(dc, ref header, Native.DIB_RGB_COLORS, out IntPtr bits,
                                             IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            Native.DeleteDC(dc);
            Log.Write($"cursor not drawn: could not allocate a {shot.Width}x{shot.Height} image");
            return;
        }
        IntPtr old = Native.SelectObject(dc, dib);
        try
        {
            Marshal.Copy(shot.Bgra, 0, bits, shot.Bgra.Length);
            if (!DrawIconEx(dc, x, y, _icon, 0, 0, 0, IntPtr.Zero, DI_NORMAL))
                Log.Write($"cursor not drawn: DrawIconEx failed ({Marshal.GetLastPInvokeError()})");
            Native.GdiFlush();
            Marshal.Copy(bits, shot.Bgra, 0, shot.Bgra.Length);
        }
        finally
        {
            _ = Native.SelectObject(dc, old);
            _ = Native.DeleteObject(dib);
            _ = Native.DeleteDC(dc);
        }
    }

    public void Dispose()
    {
        if (_icon == IntPtr.Zero) return;
        DestroyIcon(_icon);
        _icon = IntPtr.Zero;
    }
}

/// <summary>
/// A minimal PNG writer: 8-bit RGB, one IDAT, the Sub filter on every row. Written here rather
/// than taken from System.Drawing, which went with Windows Forms and would undo the trimming
/// that took the exe from 56 MB to 12. Alpha is dropped on purpose: a screen has none worth
/// keeping, and a stray low alpha byte from a capture would turn into unwanted transparency
/// in whatever the image is pasted into.
/// </summary>
internal static class Png
{
    private static readonly uint[] CrcTable = MakeCrcTable();

    public static byte[] FromBgra(Shot s)
    {
        int w = s.Width, h = s.Height, stride = w * 3;
        var raw = new byte[(stride + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int src = y * w * 4, dst = y * (stride + 1);
            raw[dst++] = 1;   // Sub: each byte minus the same channel one pixel to the left
            byte pr = 0, pg = 0, pb = 0;
            for (int x = 0; x < w; x++, src += 4)
            {
                byte b = s.Bgra[src], g = s.Bgra[src + 1], r = s.Bgra[src + 2];
                raw[dst++] = (byte)(r - pr);
                raw[dst++] = (byte)(g - pg);
                raw[dst++] = (byte)(b - pb);
                pr = r; pg = g; pb = b;
            }
        }

        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw);
            idat = ms.ToArray();
        }

        using var png = new MemoryStream(idat.Length + 64);
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        WriteBe(ihdr, 0, (uint)w);
        WriteBe(ihdr, 4, (uint)h);
        ihdr[8] = 8;    // bit depth
        ihdr[9] = 2;    // colour type: RGB
        // compression, filter method, interlace: all 0
        Chunk(png, "IHDR"u8, ihdr);
        Chunk(png, "IDAT"u8, idat);
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(Stream s, ReadOnlySpan<byte> type, byte[] data)
    {
        var len = new byte[4];
        WriteBe(len, 0, (uint)data.Length);
        s.Write(len);
        s.Write(type);
        s.Write(data);

        uint crc = 0xFFFFFFFF;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        var c = new byte[4];
        WriteBe(c, 0, crc ^ 0xFFFFFFFF);
        s.Write(c);
    }

    private static void WriteBe(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static uint[] MakeCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}

/// <summary>
/// Puts an image on the clipboard twice over: as "PNG", which browsers, Office, Discord and
/// most editors prefer, and as a plain CF_DIB for everything older, Paint included. Must be
/// called on the thread that owns the window passed in - the UI thread.
/// </summary>
internal static class ClipboardImage
{
    private const uint CF_DIB = 8, GMEM_MOVEABLE = 0x2;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr mem);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr mem);

    public static bool TrySet(IntPtr owner, Shot s, byte[] png, out string? error)
    {
        error = null;

        // Another app may hold the clipboard for a moment (clipboard managers do); retry
        // briefly rather than fail the screenshot over it.
        bool open = false;
        for (int i = 0; i < 10 && !(open = OpenClipboard(owner)); i++) Thread.Sleep(30);
        if (!open) { error = "the clipboard is in use by another program"; return false; }

        try
        {
            EmptyClipboard();
            bool ok = Put(RegisterClipboardFormatW("PNG"), png);
            ok |= Put(CF_DIB, Dib(s));
            if (!ok) error = "the clipboard refused the image";
            return ok;
        }
        finally { CloseClipboard(); }
    }

    /// <summary>The system owns the memory once SetClipboardData succeeds; free it if not.</summary>
    private static bool Put(uint format, byte[] data)
    {
        if (format == 0) return false;
        IntPtr mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (mem == IntPtr.Zero) return false;
        IntPtr p = GlobalLock(mem);
        if (p == IntPtr.Zero) { GlobalFree(mem); return false; }
        Marshal.Copy(data, 0, p, data.Length);
        GlobalUnlock(mem);
        if (SetClipboardData(format, mem) != IntPtr.Zero) return true;
        GlobalFree(mem);
        return false;
    }

    /// <summary>
    /// A 32-bit BI_RGB DIB, rows bottom-up as the format requires, alpha forced opaque: some
    /// programs honour the fourth byte of a CF_DIB and some ignore it, and an image that is
    /// opaque in one and see-through in another is worse than either.
    /// </summary>
    private static byte[] Dib(Shot s)
    {
        int row = s.Width * 4;
        var dib = new byte[40 + row * s.Height];
        BitConverter.TryWriteBytes(dib.AsSpan(0), 40);            // biSize
        BitConverter.TryWriteBytes(dib.AsSpan(4), s.Width);
        BitConverter.TryWriteBytes(dib.AsSpan(8), s.Height);      // positive: bottom-up
        BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);     // planes
        BitConverter.TryWriteBytes(dib.AsSpan(14), (short)32);    // bit count
        // compression BI_RGB (0) and everything after: zero
        for (int y = 0; y < s.Height; y++)
        {
            int dst = 40 + (s.Height - 1 - y) * row;
            Buffer.BlockCopy(s.Bgra, y * row, dib, dst, row);
            for (int a = dst + 3; a < dst + row; a += 4) dib[a] = 255;
        }
        return dib;
    }
}
