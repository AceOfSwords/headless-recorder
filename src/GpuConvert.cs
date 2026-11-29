using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Recorder;

/// <summary>
/// Crops, scales and converts a captured BGRA texture to NV12 on the GPU, in one blit, before
/// anything crosses the bus.
///
/// WHY. The WGC backend was capturing 63 fps under load and losing a third of it in the pipe:
/// 3440x1440 BGRA is 19.8 MB a frame, 1.25 GB/s out of VRAM and straight back up again for
/// AMF to encode. NV12 is half the bytes for free, because hevc_amf encodes 4:2:0 whatever we
/// hand it - full 4:4:4 BGRA was shipping chroma across the bus for the encoder to discard on
/// arrival. Scaling below 1.0 is a further saving and is NOT free; that one is the user's call.
///
/// ID3D11VideoProcessor does the conversion on fixed-function video hardware rather than the
/// 3D engine the game has pinned, and it does crop, scale and colour conversion in the same
/// call, so the old CopySubresourceRegion crop disappears into it.
///
/// The interop here comes from Vortice rather than being hand-declared like the rest of
/// Wgc.cs. ID3D11VideoContext has fifty-odd vtable slots before VideoProcessorBlt and no SDK
/// header exists on this machine to count them against; a miscount is an unrecoverable crash,
/// not an exception. Generated bindings are the honest way to get this right.
/// </summary>
internal sealed class GpuConverter : IDisposable
{
    public int OutWidth { get; private set; }
    public int OutHeight { get; private set; }

    /// <summary>Bytes per converted frame: a full Y plane plus a half-height interleaved UV plane.</summary>
    public int FrameBytes => OutWidth * OutHeight * 3 / 2;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private ID3D11VideoDevice _videoDevice = null!;
    private ID3D11VideoContext _videoContext = null!;
    private ID3D11VideoProcessorEnumerator _enumerator = null!;
    private ID3D11VideoProcessor _processor = null!;
    private ID3D11Texture2D _nv12 = null!;
    private ID3D11Texture2D _staging = null!;
    private ID3D11VideoProcessorOutputView _outputView = null!;

    // WGC recycles a small set of textures through the frame pool, so the input views are worth
    // keeping. Keyed by native pointer because that is what identifies the underlying texture.
    private readonly Dictionary<IntPtr, ID3D11VideoProcessorInputView> _inputViews = new();
    private const int MaxCachedInputViews = 8;
    private readonly Lock _gate = new();

    /// <summary>
    /// Returns null and sets <paramref name="error"/> rather than throwing: every failure here
    /// is recoverable by falling back to the BGRA path, and a recording that is merely bigger
    /// beats a recording that did not happen.
    /// </summary>
    public static GpuConverter? TryCreate(IntPtr devicePtr, Rectangle crop, double scale,
                                          out string error)
    {
        error = string.Empty;
        var c = new GpuConverter();
        try
        {
            c.Init(devicePtr, crop, scale);
            return c;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            c.Dispose();
            return null;
        }
    }

    private void Init(IntPtr devicePtr, Rectangle crop, double scale)
    {
        if (crop.Width <= 0 || crop.Height <= 0)
            throw new ArgumentException("capture rectangle is empty");

        // NV12 carries one chroma sample per 2x2 block, so both dimensions must be even. Round
        // down: a row of padding is less wrong than a row of garbage.
        int outW = Math.Max(2, (int)Math.Round(crop.Width * scale)) & ~1;
        int outH = Math.Max(2, (int)Math.Round(crop.Height * scale)) & ~1;
        OutWidth = outW;
        OutHeight = outH;


        // AddRef: the caller owns its pointer and releases it independently of us.
        Marshal.AddRef(devicePtr);
        _device = new ID3D11Device(devicePtr);
        _context = _device.ImmediateContext;

        _videoDevice = _device.QueryInterface<ID3D11VideoDevice>();
        _videoContext = _context.QueryInterface<ID3D11VideoContext>();

        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)crop.Width,
            InputHeight = (uint)crop.Height,
            OutputWidth = (uint)outW,
            OutputHeight = (uint)outH,
            Usage = VideoUsage.PlaybackNormal,
        };
        _enumerator = _videoDevice.CreateVideoProcessorEnumerator(content);
        _processor = _videoDevice.CreateVideoProcessor(_enumerator, 0);

        _nv12 = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)outW,
            Height = (uint)outH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
        });

        _staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)outW,
            Height = (uint)outH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });

        _outputView = _videoDevice.CreateVideoProcessorOutputView(
            _nv12, _enumerator,
            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });

        // The whole output is written every frame, so no background shows through and no
        // history is needed. Auto processing off: we want a plain resample, not the driver's
        // idea of enhancement, which on some drivers is sharpening we did not ask for.
        // Colour is stated explicitly, never left to the driver default, which is commonly
        // studio-range BT.601. The profiles tag the stream bt709 full-range via setparams, and
        // a tag that disagrees with the pixels is exactly how footage ends up washed out or
        // crushed. Input is full-range RGB because that is what WGC hands us.
        // Usage 0 is playback, RGB_Range 0 is full-range 0-255 input, YCbCr_Matrix 1 is BT.709,
        // Nominal_Range 0-255 keeps the luma full-range on the way out.
        var full709 = new VideoProcessorColorSpace
        {
            Usage = 0,
            RGB_Range = 0,
            YCbCr_Matrix = 1,
            Nominal_Range = (uint)VideoProcessorNominalRange.Range_0_255,
        };
        _videoContext.VideoProcessorSetStreamColorSpace(_processor, 0, full709);
        _videoContext.VideoProcessorSetOutputColorSpace(_processor, full709);

        _videoContext.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
        _videoContext.VideoProcessorSetStreamOutputRate(_processor, 0, VideoProcessorOutputRate.Normal, false, null);
        _videoContext.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
        _videoContext.VideoProcessorSetStreamSourceRect(_processor, 0, true,
            new Vortice.RawRect(crop.Left, crop.Top, crop.Right, crop.Bottom));
        _videoContext.VideoProcessorSetStreamDestRect(_processor, 0, true,
            new Vortice.RawRect(0, 0, outW, outH));
        _videoContext.VideoProcessorSetOutputTargetRect(_processor, true,
            new Vortice.RawRect(0, 0, outW, outH));
    }


    /// <summary>
    /// Blits the captured texture into NV12 and copies the result into <paramref name="dest"/>,
    /// which must hold <see cref="FrameBytes"/>. Returns false if the GPU refused the frame.
    /// </summary>
    public bool Convert(IntPtr sourceTexture, byte[] dest)
    {
        if (dest.Length < FrameBytes) return false;

        lock (_gate)
        {
            var input = InputViewFor(sourceTexture);
            if (input == null) return false;

            var stream = new VideoProcessorStream
            {
                Enable = true,
                OutputIndex = 0,
                InputFrameOrField = 0,
                PastFrames = 0,
                FutureFrames = 0,
                InputSurface = input,
            };
            _videoContext.VideoProcessorBlt(_processor, _outputView, 0, 1, new[] { stream });

            _context.CopyResource(_staging, _nv12);

            var map = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                CopyPlanes(map, dest);
            }
            finally { _context.Unmap(_staging, 0); }
        }
        return true;
    }

    /// <summary>
    /// An NV12 mapping is one allocation: OutHeight rows of luma, then OutHeight/2 rows of
    /// interleaved chroma, both at the same row pitch. The pitch is the GPU's, not the frame's,
    /// so every row is copied individually - ffmpeg wants the planes packed tight.
    /// </summary>
    private unsafe void CopyPlanes(MappedSubresource map, byte[] dest)
    {
        byte* src = (byte*)map.DataPointer;
        int pitch = (int)map.RowPitch;

        fixed (byte* d = dest)
        {
            for (int y = 0; y < OutHeight; y++)
                Buffer.MemoryCopy(src + (long)y * pitch, d + (long)y * OutWidth, OutWidth, OutWidth);

            byte* uv = src + (long)pitch * OutHeight;
            byte* duv = d + (long)OutWidth * OutHeight;
            int uvRows = OutHeight / 2;
            for (int y = 0; y < uvRows; y++)
                Buffer.MemoryCopy(uv + (long)y * pitch, duv + (long)y * OutWidth, OutWidth, OutWidth);
        }
    }

    private ID3D11VideoProcessorInputView? InputViewFor(IntPtr texture)
    {
        if (_inputViews.TryGetValue(texture, out var cached)) return cached;

        // Normally two or three textures recycle forever. If WGC ever reallocates its pool -
        // a device change, an HDR toggle - each new texture would add a view that pins a dead
        // full-size texture for the rest of the recording. Past a handful, start over.
        if (_inputViews.Count >= MaxCachedInputViews)
        {
            foreach (var v in _inputViews.Values) v.Dispose();
            _inputViews.Clear();
        }

        try
        {
            Marshal.AddRef(texture);
            using var tex = new ID3D11Texture2D(texture);
            var view = _videoDevice.CreateVideoProcessorInputView(tex, _enumerator,
                new VideoProcessorInputViewDescription
                {
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    FourCC = 0,
                });
            _inputViews[texture] = view;
            return view;
        }
        catch (Exception ex)
        {
            Log.Write("wgc: could not create a video input view: " + ex.Message);
            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var v in _inputViews.Values) { try { v.Dispose(); } catch { } }
            _inputViews.Clear();
        }
        try { _outputView?.Dispose(); } catch { }
        try { _staging?.Dispose(); } catch { }
        try { _nv12?.Dispose(); } catch { }
        try { _processor?.Dispose(); } catch { }
        try { _enumerator?.Dispose(); } catch { }
        try { _videoContext?.Dispose(); } catch { }
        try { _videoDevice?.Dispose(); } catch { }
        try { _context?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
    }
}
