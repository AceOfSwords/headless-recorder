using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Recorder;

/// <summary>
/// Crops, scales and converts a captured BGRA texture to NV12 on the GPU, in one pass, before
/// anything crosses the bus.
///
/// TWO WAYS TO DO IT. The default is a small compute shader of our own; the fallback, and the
/// only path before it, is the driver's ID3D11VideoProcessor (capture.converter: video).
///
/// They differ in how the colour is halved, which is what decides how ClearType text looks.
/// NV12 keeps one colour sample per 2x2 block of pixels. The shader averages the four; the
/// AMD driver's video processor was measured keeping one of the four and dropping the rest -
/// it scored exactly like ffmpeg's nearest-neighbour filter on syntax-coloured code, 9.85 dB
/// chroma SSIM against 11.10 for a 2x2 average, at QP 10 where the encoder hides nothing.
/// Dropped samples are what turn coloured text fringes blotchy. Luma is identical either way.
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
/// The cost of the shader is one dispatch on the 3D engine, where the video processor ran on
/// fixed-function video hardware. It is a single pass over the frame - trivial work - but it
/// queues behind whatever a game has submitted, which is why the video path stays selectable.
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

    /// <summary>Which path is converting, for the log: "compute" or "video".</summary>
    public string Method => _shader != null ? "compute" : "video";

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private Rectangle _crop;
    private double _scale;

    // The picture inside the output frame. Normally the whole frame; smaller only when the
    // frame was padded up to a minimum size, centred, with black around it.
    private int _contentW, _contentH, _padX, _padY;

    /// <summary>True if the frame was padded up to the minimum size the encoder needs.</summary>
    public bool Padded => _contentW != OutWidth || _contentH != OutHeight;

    // Video processor path.
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private ID3D11Texture2D? _nv12;
    private ID3D11Texture2D? _staging;
    private ID3D11VideoProcessorOutputView? _outputView;

    // WGC recycles a small set of textures through the frame pool, so the input views are worth
    // keeping. Keyed by native pointer because that is what identifies the underlying texture.
    private readonly Dictionary<IntPtr, ID3D11VideoProcessorInputView> _inputViews = new();
    private const int MaxCachedInputViews = 8;
    private readonly Lock _gate = new();

    // Compute path. Luma and chroma go to two ordinary textures rather than the two planes of
    // one NV12 texture: writing NV12 from a shader needs planar UAV support that drivers do not
    // all have, and the planes are copied out row by row into NV12 layout anyway.
    private ID3D11ComputeShader? _shader;
    private ID3D11Buffer? _params;
    private ID3D11SamplerState? _sampler;
    private ID3D11Texture2D? _y, _uv, _yStaging, _uvStaging;
    private ID3D11UnorderedAccessView? _yUav, _uvUav;
    private readonly Dictionary<IntPtr, (ID3D11ShaderResourceView View, int W, int H)> _srvs = new();

    /// <summary>
    /// One thread per 2x2 block of output: four luma samples, and one chroma sample from the
    /// average of the four. Full-range BT.709, matching the setparams tag in the profiles and
    /// the video processor's explicit colour space. At scale 1 every source pixel is loaded
    /// exactly; below 1 it is sampled bilinearly, as the video processor did.
    /// </summary>
    private const string ShaderSource = """
        cbuffer Params : register(b0)
        {
            int2   origin;   // crop top-left, in source pixels
            uint2  outSize;  // even in both dimensions
            float2 stride;   // source pixels per output pixel; exactly 1 at scale 1
            float2 invSrc;   // 1 / source texture size, for bilinear sampling
            int2   pad;      // where the picture starts in the frame; even, 0 unless padded
            uint2  content;  // the picture's size; even, equal to outSize unless padded
        };
        Texture2D<float4>         src   : register(t0);
        SamplerState              lin   : register(s0);
        RWTexture2D<unorm float>  outY  : register(u0);
        RWTexture2D<unorm float2> outUV : register(u1);

        static const float3 KY = float3(0.2126, 0.7152, 0.0722);

        float3 Fetch(uint2 p)
        {
            [branch] if (stride.x == 1.0 && stride.y == 1.0)
                return src.Load(int3(origin + int2(p), 0)).rgb;
            float2 at = (float2(origin) + (float2(p) + 0.5) * stride) * invSrc;
            return src.SampleLevel(lin, at, 0).rgb;
        }

        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            uint2 c = id.xy;
            uint2 p = c * 2;
            if (p.x >= outSize.x || p.y >= outSize.y) return;

            // Padding is black. pad and content are even, so a 2x2 block is either wholly
            // picture or wholly padding and the chroma average never mixes the two.
            int2 r = int2(p) - pad;
            if (r.x < 0 || r.y < 0 || r.x >= (int)content.x || r.y >= (int)content.y)
            {
                outY[p] = 0; outY[p + uint2(1, 0)] = 0;
                outY[p + uint2(0, 1)] = 0; outY[p + uint2(1, 1)] = 0;
                outUV[c] = float2(0.5, 0.5);
                return;
            }
            uint2 q = uint2(r);

            float3 a = Fetch(q);
            float3 b = Fetch(q + uint2(1, 0));
            float3 d = Fetch(q + uint2(0, 1));
            float3 e = Fetch(q + uint2(1, 1));
            outY[p]               = dot(a, KY);
            outY[p + uint2(1, 0)] = dot(b, KY);
            outY[p + uint2(0, 1)] = dot(d, KY);
            outY[p + uint2(1, 1)] = dot(e, KY);

            float3 m = (a + b + d + e) * 0.25;
            float  y = dot(m, KY);
            outUV[c] = float2((m.b - y) / 1.8556 + 0.5, (m.r - y) / 1.5748 + 0.5);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderParams
    {
        public int OriginX, OriginY;
        public uint OutW, OutH;
        public float StrideX, StrideY;
        public float InvSrcW, InvSrcH;
        public int PadX, PadY;
        public uint ContentW, ContentH;
    }

    /// <summary>
    /// Returns null and sets <paramref name="error"/> rather than throwing: every failure here
    /// is recoverable by falling back to the BGRA path, and a recording that is merely bigger
    /// beats a recording that did not happen. <paramref name="useCompute"/> asks for the shader;
    /// if it cannot be set up, the video processor is used instead and the reason is logged.
    /// </summary>
    public static GpuConverter? TryCreate(IntPtr devicePtr, Rectangle crop, double scale,
                                          bool useCompute, Size minSize, out string error)
    {
        error = string.Empty;
        var c = new GpuConverter();
        try
        {
            c.Init(devicePtr, crop, scale, useCompute, minSize);
            return c;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            c.Dispose();
            return null;
        }
    }

    /// <param name="minSize">
    /// The smallest frame the encoder accepts; a smaller picture is centred in a black frame
    /// this size. AMD's encoders reject small frames - an RX 9070 XT failed AV1 at 182x122 and
    /// HEVC at 320x240 - and on an RX 6950 XT a 128x128 HEVC test frame hung the driver
    /// outright. Padding rather than recording more of the screen keeps the recording to
    /// exactly what was selected, and works for a captured window, which has nothing around it.
    /// </param>
    private void Init(IntPtr devicePtr, Rectangle crop, double scale, bool useCompute, Size minSize)
    {
        if (crop.Width <= 0 || crop.Height <= 0)
            throw new ArgumentException("capture rectangle is empty");

        // NV12 carries one chroma sample per 2x2 block, so both dimensions must be even. Round
        // down: a row of padding is less wrong than a row of garbage.
        int contentW = Math.Max(2, (int)Math.Round(crop.Width * scale)) & ~1;
        int contentH = Math.Max(2, (int)Math.Round(crop.Height * scale)) & ~1;
        int outW = Math.Max(contentW, minSize.Width & ~1);
        int outH = Math.Max(contentH, minSize.Height & ~1);
        OutWidth = outW;
        OutHeight = outH;
        _contentW = contentW;
        _contentH = contentH;
        // Even, so 2x2 chroma blocks line up with the picture's edge.
        _padX = ((outW - contentW) / 2) & ~1;
        _padY = ((outH - contentH) / 2) & ~1;
        _crop = crop;
        _scale = scale;

        // AddRef: the caller owns its pointer and releases it independently of us.
        Marshal.AddRef(devicePtr);
        _device = new ID3D11Device(devicePtr);
        _context = _device.ImmediateContext;

        if (useCompute)
        {
            try
            {
                InitCompute();
                return;
            }
            catch (Exception ex)
            {
                DisposeCompute();
                Log.Write("wgc: compute converter unavailable, using the video processor: " + ex.Message);
            }
        }
        InitVideo();
    }

    private void InitCompute()
    {
        var bytecode = Vortice.D3DCompiler.Compiler.Compile(
            ShaderSource, "main", "nv12.hlsl", "cs_5_0");
        _shader = _device.CreateComputeShader(bytecode.Span);

        _params = _device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<ShaderParams>(), BindFlags.ConstantBuffer));
        _sampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);

        _y = _device.CreateTexture2D(Plane(OutWidth, OutHeight, Format.R8_UNorm));
        _uv = _device.CreateTexture2D(Plane(OutWidth / 2, OutHeight / 2, Format.R8G8_UNorm));
        _yStaging = _device.CreateTexture2D(Staging(OutWidth, OutHeight, Format.R8_UNorm));
        _uvStaging = _device.CreateTexture2D(Staging(OutWidth / 2, OutHeight / 2, Format.R8G8_UNorm));
        _yUav = _device.CreateUnorderedAccessView(_y);
        _uvUav = _device.CreateUnorderedAccessView(_uv);
    }

    private static Texture2DDescription Plane(int w, int h, Format f) => new()
    {
        Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = f,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default, BindFlags = BindFlags.UnorderedAccess,
    };

    private static Texture2DDescription Staging(int w, int h, Format f) => new()
    {
        Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = f,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
    };

    private void InitVideo()
    {
        var crop = _crop;
        int outW = OutWidth, outH = OutHeight;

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
        // The picture goes in its own rectangle, centred when the frame is padded; the rest of
        // the frame is filled with the background colour, black.
        _videoContext.VideoProcessorSetStreamDestRect(_processor, 0, true,
            new Vortice.RawRect(_padX, _padY, _padX + _contentW, _padY + _contentH));
        _videoContext.VideoProcessorSetOutputTargetRect(_processor, true,
            new Vortice.RawRect(0, 0, outW, outH));
        _videoContext.VideoProcessorSetOutputBackgroundColor(_processor, false,
            new VideoColor { Rgba = new VideoColorRgba { R = 0, G = 0, B = 0, A = 1 } });
    }


    /// <summary>
    /// Converts the captured texture to NV12 and copies the result into <paramref name="dest"/>,
    /// which must hold <see cref="FrameBytes"/>. Returns false if the GPU refused the frame.
    /// </summary>
    public bool Convert(IntPtr sourceTexture, byte[] dest)
    {
        if (dest.Length < FrameBytes) return false;

        lock (_gate)
        {
            if (_shader != null)
            {
                var view = ShaderViewFor(sourceTexture);
                if (view != null) return ConvertCompute(view.Value, dest);
                // The texture cannot be read by a shader. It will not change for the rest of
                // the recording, so switch for good rather than failing frame after frame.
                if (!SwitchToVideo()) return false;
            }
            return ConvertVideo(sourceTexture, dest);
        }
    }

    private bool ConvertCompute((ID3D11ShaderResourceView View, int W, int H) src, byte[] dest)
    {
        var p = new ShaderParams
        {
            OriginX = _crop.Left, OriginY = _crop.Top,
            OutW = (uint)OutWidth, OutH = (uint)OutHeight,
            // Exactly 1 at scale 1, so the shader takes its exact-load path.
            StrideX = _scale == 1.0 ? 1f : (float)_crop.Width / _contentW,
            StrideY = _scale == 1.0 ? 1f : (float)_crop.Height / _contentH,
            InvSrcW = 1f / src.W, InvSrcH = 1f / src.H,
            PadX = _padX, PadY = _padY,
            ContentW = (uint)_contentW, ContentH = (uint)_contentH,
        };
        _context.UpdateSubresource(in p, _params!);

        _context.CSSetShader(_shader!);
        _context.CSSetConstantBuffer(0, _params);
        _context.CSSetShaderResource(0, src.View);
        _context.CSSetSampler(0, _sampler);
        _context.CSSetUnorderedAccessView(0, _yUav);
        _context.CSSetUnorderedAccessView(1, _uvUav);
        _context.Dispatch((uint)(OutWidth / 2 + 7) / 8, (uint)(OutHeight / 2 + 7) / 8, 1);

        // Unbind, so the capture texture is not still bound as a shader input when WGC hands
        // it back to the compositor, and the planes are not bound for writing while copied.
        _context.CSSetShaderResource(0, null!);
        _context.CSSetUnorderedAccessView(0, null!);
        _context.CSSetUnorderedAccessView(1, null!);
        _context.CSSetShader(null!);

        _context.CopyResource(_yStaging!, _y!);
        _context.CopyResource(_uvStaging!, _uv!);
        CopyMapped(_yStaging!, dest, 0, OutHeight);
        CopyMapped(_uvStaging!, dest, OutWidth * OutHeight, OutHeight / 2);
        return true;
    }

    /// <summary>
    /// Copies <paramref name="rows"/> rows of OutWidth bytes out of a mapped staging texture.
    /// Both planes are OutWidth bytes wide: luma is one byte per pixel, chroma two bytes per
    /// half-width sample.
    /// </summary>
    private unsafe void CopyMapped(ID3D11Texture2D staging, byte[] dest, int offset, int rows)
    {
        var map = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            byte* s = (byte*)map.DataPointer;
            int pitch = (int)map.RowPitch;
            fixed (byte* d = dest)
            {
                for (int y = 0; y < rows; y++)
                    Buffer.MemoryCopy(s + (long)y * pitch, d + offset + (long)y * OutWidth,
                                      OutWidth, OutWidth);
            }
        }
        finally { _context.Unmap(staging, 0); }
    }

    private (ID3D11ShaderResourceView, int, int)? ShaderViewFor(IntPtr texture)
    {
        if (_srvs.TryGetValue(texture, out var cached)) return cached;

        if (_srvs.Count >= MaxCachedInputViews)
        {
            foreach (var v in _srvs.Values) v.View.Dispose();
            _srvs.Clear();
        }

        try
        {
            Marshal.AddRef(texture);
            using var tex = new ID3D11Texture2D(texture);
            var desc = tex.Description;
            var view = _device.CreateShaderResourceView(tex);
            var entry = (view, (int)desc.Width, (int)desc.Height);
            _srvs[texture] = entry;
            return entry;
        }
        catch (Exception ex)
        {
            Log.Write("wgc: capture texture is not readable by a shader (" + ex.Message +
                      "), switching to the video processor");
            return null;
        }
    }

    private bool SwitchToVideo()
    {
        DisposeCompute();
        try
        {
            InitVideo();
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("wgc: video processor unavailable too: " + ex.Message);
            return false;
        }
    }

    private bool ConvertVideo(IntPtr sourceTexture, byte[] dest)
    {
        if (_videoContext == null) return false;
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
        _videoContext.VideoProcessorBlt(_processor!, _outputView!, 0, 1, new[] { stream });

        _context.CopyResource(_staging!, _nv12!);

        var map = _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            CopyPlanes(map, dest);
        }
        finally { _context.Unmap(_staging!, 0); }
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
            var view = _videoDevice!.CreateVideoProcessorInputView(tex, _enumerator!,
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

    private void DisposeCompute()
    {
        foreach (var v in _srvs.Values) { try { v.View.Dispose(); } catch { } }
        _srvs.Clear();
        try { _yUav?.Dispose(); } catch { }
        try { _uvUav?.Dispose(); } catch { }
        try { _y?.Dispose(); } catch { }
        try { _uv?.Dispose(); } catch { }
        try { _yStaging?.Dispose(); } catch { }
        try { _uvStaging?.Dispose(); } catch { }
        try { _sampler?.Dispose(); } catch { }
        try { _params?.Dispose(); } catch { }
        try { _shader?.Dispose(); } catch { }
        _yUav = _uvUav = null;
        _y = _uv = _yStaging = _uvStaging = null;
        _sampler = null; _params = null; _shader = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var v in _inputViews.Values) { try { v.Dispose(); } catch { } }
            _inputViews.Clear();
            DisposeCompute();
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
