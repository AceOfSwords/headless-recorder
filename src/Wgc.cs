using System.Runtime.ExceptionServices;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace Recorder;

/// <summary>
/// Windows.Graphics.Capture backend.
///
/// WHY THIS EXISTS. ddagrab uses the Desktop Duplication API, which hands over frames when
/// the desktop compositor gets scheduled. When a game pins the 3D engine at ~99% the
/// compositor is scheduled late and irregularly, so DDA delivers 20-40 fps with heavy jitter
/// no matter what the encoder is doing. WGC is a different acquisition path: it is tied to
/// the target window presentation rather than to desktop composition, which is why OBS users
/// report its Window Capture mode holding up where Display Capture stutters.
///
/// It is NOT a graphics hook - nothing is injected into the target process, so there is no
/// anti-cheat exposure. It also still reads out of VRAM, so it can still queue behind a
/// saturated GPU. Whether it actually beats DDA here is a measurement, not a promise.
///
/// FFmpeg has no WGC input, so frames are captured here and piped to it as rawvideo bgra.
/// </summary>
internal sealed class WgcCapture : IDisposable
{
    // ---------- native ----------

    private const uint D3D11_SDK_VERSION = 7;
    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const uint D3D11_MAP_READ_WRITE = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BOX
    {
        public uint left, top, front, right, bottom, back;
    }

    // Declared flat, with every base member repeated in vtable order, exactly as in
    // Monitors.cs: C# interface inheritance does not guarantee COM vtable layout. Only the
    // ORDER matters for slots that are never called, so those are bare placeholders - the
    // signature of a slot we do not invoke is never marshalled.
    [ComImport, System.Runtime.InteropServices.Guid("db6f6ddb-ac77-4e88-8253-819df9bbf140"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3D11Device
    {
        [PreserveSig] int CreateBuffer(IntPtr d, IntPtr sd, out IntPtr r);           // 3
        [PreserveSig] int CreateTexture1D(IntPtr d, IntPtr sd, out IntPtr r);        // 4
        [PreserveSig] int CreateTexture2D(ref D3D11_TEXTURE2D_DESC desc,             // 5
                                          IntPtr initialData, out IntPtr tex);
    }

    // [PreserveSig] on every void: these methods return void in C++, NOT an HRESULT. Without
    // it the CLR reads whatever happens to be in the return register and raises a COMException
    // for any value with the top bit set - intermittently, depending on what the last call left
    // behind. That is what "COMException (0xDF104770) at Unmap" was: not a wrong vtable slot,
    // a right slot with a fabricated error code. It passed the self-test the first time by luck.
    [ComImport, System.Runtime.InteropServices.Guid("c0bfa96c-e089-44fb-8eaf-26f8796190da"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3D11DeviceContext
    {
        // ID3D11DeviceChild
        [PreserveSig] void GetDevice(out IntPtr d);                                                // 3
        [PreserveSig] int GetPrivateData(ref Guid g, ref uint s, IntPtr d);          // 4
        [PreserveSig] int SetPrivateData(ref Guid g, uint s, IntPtr d);              // 5
        [PreserveSig] int SetPrivateDataInterface(ref Guid g, IntPtr d);             // 6
        // ID3D11DeviceContext
        [PreserveSig] void VSSetConstantBuffers();                                                 // 7
        [PreserveSig] void PSSetShaderResources();                                                 // 8
        [PreserveSig] void PSSetShader();                                                          // 9
        [PreserveSig] void PSSetSamplers();                                                        // 10
        [PreserveSig] void VSSetShader();                                                          // 11
        [PreserveSig] void DrawIndexed();                                                          // 12
        [PreserveSig] void Draw();                                                                 // 13
        [PreserveSig] int Map(IntPtr res, uint sub, uint mapType, uint mapFlags,     // 14
                              out D3D11_MAPPED_SUBRESOURCE mapped);
        [PreserveSig] void Unmap(IntPtr res, uint sub);                                            // 15
        [PreserveSig] void PSSetConstantBuffers();                                                 // 16
        [PreserveSig] void IASetInputLayout();                                                     // 17
        [PreserveSig] void IASetVertexBuffers();                                                    // 18
        [PreserveSig] void IASetIndexBuffer();                                                      // 19
        [PreserveSig] void DrawIndexedInstanced();                                                  // 20
        [PreserveSig] void DrawInstanced();                                                         // 21
        [PreserveSig] void GSSetConstantBuffers();                                                  // 22
        [PreserveSig] void GSSetShader();                                                           // 23
        [PreserveSig] void IASetPrimitiveTopology();                                                // 24
        [PreserveSig] void VSSetShaderResources();                                                  // 25
        [PreserveSig] void VSSetSamplers();                                                         // 26
        [PreserveSig] void Begin();                                                                 // 27
        [PreserveSig] void End();                                                                   // 28
        [PreserveSig] void GetData();                                                               // 29
        [PreserveSig] void SetPredication();                                                        // 30
        [PreserveSig] void GSSetShaderResources();                                                  // 31
        [PreserveSig] void GSSetSamplers();                                                         // 32
        [PreserveSig] void OMSetRenderTargets();                                                    // 33
        [PreserveSig] void OMSetRenderTargetsAndUnorderedAccessViews();                             // 34
        [PreserveSig] void OMSetBlendState();                                                       // 35
        [PreserveSig] void OMSetDepthStencilState();                                                // 36
        [PreserveSig] void SOSetTargets();                                                          // 37
        [PreserveSig] void DrawAuto();                                                              // 38
        [PreserveSig] void DrawIndexedInstancedIndirect();                                          // 39
        [PreserveSig] void DrawInstancedIndirect();                                                 // 40
        [PreserveSig] void Dispatch();                                                              // 41
        [PreserveSig] void DispatchIndirect();                                                      // 42
        [PreserveSig] void RSSetState();                                                            // 43
        [PreserveSig] void RSSetViewports();                                                        // 44
        [PreserveSig] void RSSetScissorRects();                                                     // 45
        [PreserveSig] void CopySubresourceRegion(IntPtr dst, uint dstSub, uint dstX, uint dstY,     // 46
                                   uint dstZ, IntPtr src, uint srcSub, ref D3D11_BOX box);
    }

    [ComImport, System.Runtime.InteropServices.Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig] int GetInterface(ref Guid iid, out IntPtr obj);
    }

    [ComImport, System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig] int CreateForWindow(IntPtr hwnd, ref Guid iid, out IntPtr item);
        [PreserveSig] int CreateForMonitor(IntPtr hmon, ref Guid iid, out IntPtr item);
    }

    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_GraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");

    private const string GraphicsCaptureItemClassId = "Windows.Graphics.Capture.GraphicsCaptureItem";
    private const string CaptureSessionClassId = "Windows.Graphics.Capture.GraphicsCaptureSession";

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelCount, uint sdkVersion,
        out IntPtr device, out int featureLevel, out IntPtr immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string src, int len, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    // ---------- state ----------

    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>What is actually being written to the pipe: "nv12" or "bgra".
    /// Read AFTER Create, because it reflects whether the GPU converter came up.</summary>
    public string PixelFormat { get; private set; } = "bgra";

    /// <summary>Raised on a WinRT thread when the captured window or display goes away.</summary>
    public event Action? TargetClosed;

    /// <summary>
    /// Raised once, on the writer thread, when the first frame has gone down the pipe, with the
    /// time in 100 ns QPC units. A frame is several megabytes and the pipe holds 64 KB, so the
    /// write only returns once ffmpeg has read it - which is the moment
    /// -use_wallclock_as_timestamps dates as video time zero. SystemAudio starts its own
    /// timeline there, so the two streams agree on when zero was.
    /// </summary>
    public event Action<long>? FirstFrameWritten;

    /// <summary>Bytes per frame on the wire, which is what the buffers are sized to.</summary>
    public int FrameBytes => _converter?.FrameBytes ?? (Width * Height * 4);

    private long _captured;
    private long _written;
    private long _droppedQueueFull;
    private long _sizeMismatches;
    private long _skippedEarly;
    private long _readbackFailed;
    private long _discardedAtStop;
    // The frame limiter, in the 100 ns units of SystemRelativeTime. 0 means no limit.
    private long _frameInterval;
    private long _nextDue = long.MinValue;
    private DateTime _startedUtc;

    public long FramesCaptured => Interlocked.Read(ref _captured);
    public long FramesWritten => Interlocked.Read(ref _written);
    public long FramesDropped => Interlocked.Read(ref _droppedQueueFull);
    public long SizeMismatches => Interlocked.Read(ref _sizeMismatches);
    public long FramesSkippedEarly => Interlocked.Read(ref _skippedEarly);

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IntPtr _devicePtr, _contextPtr, _stagingPtr;
    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;

    private GpuConverter? _converter;
    private Rectangle _crop;
    private Windows.Graphics.SizeInt32 _poolSize;
    // System.Threading.Lock, not an object: this is entered on every frame arrival, and the
    // dedicated type skips the monitor-on-object-header path entirely.
    private readonly Lock _gate = new();
    private volatile bool _stopping;

    // A bounded hand-off so a stalled ffmpeg cannot make FrameArrived block the capture
    // callback. Frames dropped here are counted and reported, never silently discarded.
    private readonly BlockingCollection<byte[]> _queue =
        new(new ConcurrentQueue<byte[]>(), boundedCapacity: 8);
    private readonly ConcurrentBag<byte[]> _free = new();
    private Thread? _writer;
    private Stream? _sink;

    private BlockingCollection<Action>? _comWork;
    private Thread? _comThread;

    public static bool IsSupported()
    {
        try { return GraphicsCaptureSession.IsSupported(); }
        catch { return false; }
    }

    /// <summary>
    /// A window target captures the window itself, so it keeps working when the window is
    /// moved or partly covered. Anything else captures the display and crops.
    /// </summary>
    /// <param name="alignEven">
    /// Round the crop to even offsets and sizes, which 4:2:0 video needs. Screenshots pass
    /// false so an odd-sized window keeps its last pixel.
    /// </param>
    public static WgcCapture Create(CaptureTarget t, bool drawMouse, bool wantNv12, double scale,
                                    int targetFps, bool alignEven = true, bool computeConvert = true,
                                    Size minSize = default)
    {
        if (!IsSupported())
            throw new NotSupportedException("Windows.Graphics.Capture is not available on this system");

        var cap = new WgcCapture();
        try
        {
            cap.StartComThread();
            cap._frameInterval = targetFps > 0 ? 10_000_000L / targetFps : 0;
            cap.ComInvoke(() => cap.Init(t, drawMouse, wantNv12, scale, alignEven, computeConvert, minSize));
            return cap;
        }
        catch
        {
            cap.Dispose();
            throw;
        }
    }

    // ---------- apartment ----------

    /// <summary>
    /// Every WinRT and D3D11 object here is created on one dedicated MTA thread, and every
    /// call that touches one is marshalled back onto that thread.
    ///
    /// This is not tidiness. The tray app's thread is STA, so objects created there acquire an
    /// apartment affinity, and the session is started later from the background task that
    /// waits for ffmpeg - a thread-pool thread, which is MTA. Calling StartCapture from there
    /// fails with RPC_E_WRONG_THREAD, "the application called an interface that was marshalled
    /// for a different thread", and the capture silently produces nothing. Owning a thread
    /// outright is far simpler than tracking which call happens on which thread.
    /// </summary>
    private void StartComThread()
    {
        _comWork = new BlockingCollection<Action>();
        using var ready = new ManualResetEventSlim(false);

        _comThread = new Thread(() =>
        {
            ready.Set();
            foreach (var work in _comWork.GetConsumingEnumerable())
            {
                try { work(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "wgc-com",
        };
        _comThread.SetApartmentState(ApartmentState.MTA);
        _comThread.Start();
        ready.Wait();
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the COM thread and waits, rethrowing whatever it
    /// threw with its original stack. Runs inline if we are already on that thread, or if the
    /// pump is gone, so teardown paths cannot deadlock on themselves.
    /// </summary>
    private void ComInvoke(Action action)
    {
        var pump = _comWork;
        if (pump == null || Thread.CurrentThread == _comThread || pump.IsAddingCompleted)
        {
            action();
            return;
        }

        ExceptionDispatchInfo? failure = null;
        using var done = new ManualResetEventSlim(false);
        try
        {
            pump.Add(() =>
            {
                try { action(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                finally { done.Set(); }
            });
        }
        catch (InvalidOperationException) { action(); return; }

        done.Wait();
        failure?.Throw();
    }

    private void StopComThread()
    {
        try { _comWork?.CompleteAdding(); } catch { }
        try { _comThread?.Join(2000); } catch { }
        try { _comWork?.Dispose(); } catch { }
        _comWork = null;
        _comThread = null;
    }

    /// <summary>
    /// Proves the three vtable slots this file depends on actually are Map, Unmap and
    /// CopySubresourceRegion, by copying a known pattern between two tiny staging textures.
    ///
    /// The slot numbers in ID3D11DeviceContext above were derived by hand from the documented
    /// method order, and no SDK header was available to check them against. If any of them is
    /// wrong the result is a crash on the first captured frame, which is a terrible way to
    /// find out - so it is established here, at startup, with a message that says what broke.
    /// </summary>
    private void SelfTestInterop()
    {
        const int n = 4;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = n, Height = n, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM, SampleCount = 1, SampleQuality = 0,
            Usage = D3D11_USAGE_STAGING, BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ | D3D11_CPU_ACCESS_WRITE, MiscFlags = 0,
        };
        var dstDesc = desc;
        dstDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

        IntPtr src = IntPtr.Zero, dst = IntPtr.Zero;
        try
        {
            if (_device!.CreateTexture2D(ref desc, IntPtr.Zero, out src) < 0 ||
                _device.CreateTexture2D(ref dstDesc, IntPtr.Zero, out dst) < 0)
                throw new InvalidOperationException("D3D11 interop self-test: CreateTexture2D failed");

            if (_context!.Map(src, 0, D3D11_MAP_READ_WRITE, 0, out var w) < 0 || w.pData == IntPtr.Zero)
                throw new InvalidOperationException("D3D11 interop self-test: Map(write) failed");
            if (w.RowPitch < n * 4)
                throw new InvalidOperationException(
                    $"D3D11 interop self-test: implausible RowPitch {w.RowPitch}");
            Marshal.WriteByte(w.pData, 0, 0xAB);
            Marshal.WriteByte(w.pData + (int)w.RowPitch, 0, 0xCD);
            _context.Unmap(src, 0);

            var box = new D3D11_BOX { left = 0, top = 0, front = 0, right = n, bottom = n, back = 1 };
            _context.CopySubresourceRegion(dst, 0, 0, 0, 0, src, 0, ref box);

            if (_context.Map(dst, 0, D3D11_MAP_READ, 0, out var r) < 0 || r.pData == IntPtr.Zero)
                throw new InvalidOperationException("D3D11 interop self-test: Map(read) failed");
            byte b0 = Marshal.ReadByte(r.pData, 0);
            byte b1 = Marshal.ReadByte(r.pData + (int)r.RowPitch, 0);
            _context.Unmap(dst, 0);

            if (b0 != 0xAB || b1 != 0xCD)
                throw new InvalidOperationException(
                    $"D3D11 interop self-test: copy returned 0x{b0:X2},0x{b1:X2} instead of " +
                    "0xAB,0xCD - the ID3D11DeviceContext vtable offsets in Wgc.cs are wrong");
        }
        finally
        {
            if (src != IntPtr.Zero) Marshal.Release(src);
            if (dst != IntPtr.Zero) Marshal.Release(dst);
        }
    }

    private void Init(CaptureTarget t, bool drawMouse, bool wantNv12, double scale, bool alignEven, bool computeConvert,
                      Size minSize)
    {
        int hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero,
                                   D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0,
                                   D3D11_SDK_VERSION, out _devicePtr, out _, out _contextPtr);
        if (hr < 0) throw new InvalidOperationException($"D3D11CreateDevice failed (0x{hr:X8})");

        _device = (ID3D11Device)Marshal.GetObjectForIUnknown(_devicePtr);
        _context = (ID3D11DeviceContext)Marshal.GetObjectForIUnknown(_contextPtr);

        SelfTestInterop();

        var iidDxgi = IID_IDXGIDevice;
        hr = Marshal.QueryInterface(_devicePtr, in iidDxgi, out var dxgiPtr);
        if (hr < 0) throw new InvalidOperationException($"QueryInterface(IDXGIDevice) failed (0x{hr:X8})");
        try
        {
            hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiPtr, out var inspectable);
            if (hr < 0)
                throw new InvalidOperationException(
                    $"CreateDirect3D11DeviceFromDXGIDevice failed (0x{hr:X8})");
            try { _winrtDevice = WinRT.MarshalInspectable<IDirect3DDevice>.FromAbi(inspectable); }
            finally { Marshal.Release(inspectable); }
        }
        finally { Marshal.Release(dxgiPtr); }

        _item = t.Hwnd != IntPtr.Zero
            ? CreateItemForWindow(t.Hwnd)
            : CreateItemForMonitor(Monitors.ByIndex(t.OutputIndex).HMonitor);

        var size = _item.Size;
        if (size.Width < 32 || size.Height < 32)
            throw new InvalidOperationException($"capture target is too small ({size.Width}x{size.Height})");

        // A window item is captured whole; its own coordinates have nothing to do with the
        // monitor-local rect the selector produced. Everything else crops the display.
        _crop = t.Hwnd != IntPtr.Zero
            ? new Rectangle(0, 0, size.Width, size.Height)
            : Rectangle.Intersect(t.Local, new Rectangle(0, 0, size.Width, size.Height));

        // 4:2:0 chroma needs even dimensions, and an odd offset shifts chroma siting.
        if (alignEven)
        {
            _crop.X -= _crop.X & 1;
            _crop.Y -= _crop.Y & 1;
            _crop.Width -= _crop.Width & 1;
            _crop.Height -= _crop.Height & 1;
        }

        if (_crop.Width < 32 || _crop.Height < 32)
            throw new InvalidOperationException(
                $"crop is too small after alignment ({_crop.Width}x{_crop.Height})");

        Width = _crop.Width;
        Height = _crop.Height;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)Width,
            Height = (uint)Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleCount = 1,
            SampleQuality = 0,
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0,
        };
        hr = _device.CreateTexture2D(ref desc, IntPtr.Zero, out _stagingPtr);
        if (hr < 0) throw new InvalidOperationException($"CreateTexture2D(staging) failed (0x{hr:X8})");

        // The GPU converter is optional in the strict sense: if anything about it fails we log
        // it and keep the BGRA path, which is slower over the bus but known to work. Width and
        // Height become the OUTPUT size, so the {w}/{h} placeholders follow the scale
        // automatically and ffmpeg is never told a size we are not sending.
        if (wantNv12)
        {
            _converter = GpuConverter.TryCreate(_devicePtr, _crop, scale, computeConvert, minSize, out var convErr);
            if (_converter != null)
            {
                Width = _converter.OutWidth;
                Height = _converter.OutHeight;
                PixelFormat = "nv12";
                Log.Write($"wgc: gpu convert to nv12 ({_converter.Method}) at {Width}x{Height}" +
                          (scale < 0.999 ? $" (scale {scale:0.###} of {_crop.Width}x{_crop.Height})" : "") +
                          (_converter.Padded ? $", padded with black from {_crop.Width}x{_crop.Height}: the encoder needs at least {minSize.Width}x{minSize.Height}" : ""));
            }
            else
            {
                Log.Write("wgc: gpu nv12 conversion unavailable, falling back to bgra: " + convErr);
            }
        }

        // CreateFreeThreaded means frames arrive on the thread pool, so no DispatcherQueue is
        // needed and the WinForms message loop is never in the hot path.
        _poolSize = size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
        _session = _pool.CreateCaptureSession(_item);

        TrySetCursorCapture(drawMouse);
        TryDisableBorder();
    }

    private void TrySetCursorCapture(bool enabled)
    {
        try
        {
            if (ApiInformation.IsPropertyPresent(CaptureSessionClassId, "IsCursorCaptureEnabled"))
                _session!.IsCursorCaptureEnabled = enabled;
        }
        catch (Exception ex) { Log.Write("wgc: cursor capture not settable: " + ex.Message); }
    }

    /// <summary>
    /// The yellow capture border can only be turned off on Windows 11 (build 22000+). On
    /// Windows 10 it stays on and may show at the frame edges.
    /// </summary>
    private void TryDisableBorder()
    {
        try
        {
            if (ApiInformation.IsPropertyPresent(CaptureSessionClassId, "IsBorderRequired"))
                _session!.IsBorderRequired = false;
            else
                Log.Write("wgc: IsBorderRequired is unavailable on this Windows build, so the " +
                          "capture border cannot be turned off");
        }
        catch (Exception ex) { Log.Write("wgc: could not disable capture border: " + ex.Message); }
    }

    private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        var iid = IID_GraphicsCaptureItem;
        int hr = GetItemInterop().CreateForWindow(hwnd, ref iid, out var ptr);
        if (hr < 0) throw new InvalidOperationException($"CreateForWindow failed (0x{hr:X8})");
        try { return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
    }

    private static GraphicsCaptureItem CreateItemForMonitor(IntPtr hmon)
    {
        var iid = IID_GraphicsCaptureItem;
        int hr = GetItemInterop().CreateForMonitor(hmon, ref iid, out var ptr);
        if (hr < 0) throw new InvalidOperationException($"CreateForMonitor failed (0x{hr:X8})");
        try { return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
    }

    /// <summary>
    /// A GraphicsCaptureItem cannot be built from an HWND or HMONITOR through the projection;
    /// the activation factory interop interface is the only route.
    /// </summary>
    private static IGraphicsCaptureItemInterop GetItemInterop()
    {
        int hr = WindowsCreateString(GraphicsCaptureItemClassId,
                                     GraphicsCaptureItemClassId.Length, out var hstr);
        if (hr < 0) throw new InvalidOperationException($"WindowsCreateString failed (0x{hr:X8})");
        try
        {
            var iid = IID_IGraphicsCaptureItemInterop;
            hr = RoGetActivationFactory(hstr, ref iid, out var factory);
            if (hr < 0) throw new InvalidOperationException($"RoGetActivationFactory failed (0x{hr:X8})");
            try { return (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory); }
            finally { Marshal.Release(factory); }
        }
        finally { _ = WindowsDeleteString(hstr); }
    }

    // ---------- capture ----------

    /// <summary>
    /// Begins delivering frames into <paramref name="sink"/>. Call this only once ffmpeg is
    /// actually reading, or the pipe buffer fills while it is still opening its other inputs
    /// and the opening seconds of the recording arrive out of time. Safe to call after a stop
    /// has already been requested, in which case it does nothing.
    /// </summary>
    public void Start(Stream sink)
    {
        if (_stopping) return;

        _sink = sink;
        _startedUtc = DateTime.UtcNow;

        _writer = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "wgc-writer",
            Priority = ThreadPriority.AboveNormal,
        };
        _writer.Start();

        // On the COM thread: these objects were created there and calling them from the
        // thread-pool thread that waits for ffmpeg is what RPC_E_WRONG_THREAD is about.
        // Frames still arrive on pool threads afterwards - the frame pool is free-threaded
        // and the D3D11 device is thread-safe, so that path needs no marshalling.
        ComInvoke(() =>
        {
            _item!.Closed += (_, _) =>
            {
                // The game exited, or the window was closed, mid-recording. Frames simply stop
                // arriving: ffmpeg keeps waiting on a pipe that will never carry another frame,
                // so the tray still says "recording" over a stream that ended. Whoever owns the
                // session has to finish it, which is what this event is for.
                Log.Write("wgc: capture target closed");
                try { _queue.CompleteAdding(); } catch { }
                try { TargetClosed?.Invoke(); } catch { }
            };
            _pool!.FrameArrived += OnFrameArrived;
            _session!.StartCapture();
        });
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool pool, object _)
    {
        if (_stopping) return;

        lock (_gate)
        {
            if (_stopping) return;
            try
            {
                using var frame = pool.TryGetNextFrame();
                if (frame == null) return;

                // WGC delivers a frame per presentation, which on this desktop measured 135 a
                // second against a requested 60. ffmpeg threw the surplus away at the far end -
                // 791 frames in, 348 in the file - so we were paying full bus cost for frames
                // that were always going to be discarded. Discard them here instead, before the
                // copy.
                //
                // Frames are kept on a fixed schedule, one per 1/fps, not by the gap since the
                // last kept frame. The gap rule kept every second frame whenever two refresh
                // intervals cleared its threshold, so a 60 fps cap let 72 through on a 144 Hz
                // screen and 45 on a 90 Hz one. A schedule converges on the target whatever
                // the refresh rate: simulated at 60 to 240 Hz, with and without jitter, it
                // keeps 60.1. A frame up to a quarter interval early still counts, so a source
                // already running at the target rate is not halved by jitter. A gap longer
                // than an interval (a static window sends nothing) restarts the schedule
                // instead of letting a burst of frames catch up.
                if (_frameInterval > 0)
                {
                    long t = frame.SystemRelativeTime.Ticks;
                    if (_nextDue != long.MinValue && t < _nextDue - _frameInterval / 4)
                    {
                        Interlocked.Increment(ref _skippedEarly);
                        return;
                    }
                    _nextDue = _nextDue == long.MinValue || t - _nextDue > _frameInterval
                        ? t + _frameInterval
                        : _nextDue + _frameInterval;
                }

                // A full queue means ffmpeg is behind. Find that out before paying for the GPU
                // readback and the copy, not after.
                if (_queue.Count >= _queue.BoundedCapacity)
                {
                    Interlocked.Increment(ref _droppedQueueFull);
                    return;
                }

                // Compared against the POOL size, not the crop: the crop is deliberately a
                // sub-rectangle of the frame for region and display capture, so comparing it
                // to ContentSize would flag every single frame.
                if (frame.ContentSize.Width != _poolSize.Width ||
                    frame.ContentSize.Height != _poolSize.Height)
                {
                    // The target was resized. The frame pool keeps its original size, so the
                    // fixed crop is still copied and edges may go stale. Same rule as ddagrab:
                    // the capture rectangle is decided at start.
                    Interlocked.Increment(ref _sizeMismatches);
                }

                var buf = Rent();
                if (!CopyFrame(frame, buf))
                {
                    Interlocked.Increment(ref _readbackFailed);
                    _free.Add(buf);
                    return;
                }

                Interlocked.Increment(ref _captured);
                if (!_queue.TryAdd(buf))
                {
                    Interlocked.Increment(ref _droppedQueueFull);
                    _free.Add(buf);
                }
            }
            catch (Exception ex)
            {
                if (!_stopping) Log.Write("wgc: frame failed: " + ex.Message);
            }
        }
    }

    private bool CopyFrame(Direct3D11CaptureFrame frame, byte[] dest)
    {
        // This runs for every frame, 60+ times a second, so nothing here is left for the
        // finalizer: each projection and RCW would otherwise pin the frame's surface until
        // the finalizer thread got round to it.
        using var surface = frame.Surface;
        IntPtr surfaceUnk = WinRT.MarshalInspectable<IDirect3DSurface>.FromManaged(surface);
        if (surfaceUnk == IntPtr.Zero) return false;

        IntPtr texPtr = IntPtr.Zero;
        IDirect3DDxgiInterfaceAccess? access = null;
        try
        {
            access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(surfaceUnk);
            var iid = IID_ID3D11Texture2D;
            if (access.GetInterface(ref iid, out texPtr) < 0 || texPtr == IntPtr.Zero) return false;

            // The GPU path does crop, scale and BGRA->NV12 in a single blit, so it replaces
            // everything below rather than feeding it.
            if (_converter != null) return _converter.Convert(texPtr, dest);

            var box = new D3D11_BOX
            {
                left = (uint)_crop.X,
                top = (uint)_crop.Y,
                front = 0,
                right = (uint)(_crop.X + _crop.Width),
                bottom = (uint)(_crop.Y + _crop.Height),
                back = 1,
            };
            _context!.CopySubresourceRegion(_stagingPtr, 0, 0, 0, 0, texPtr, 0, ref box);

            if (_context.Map(_stagingPtr, 0, D3D11_MAP_READ, 0, out var mapped) < 0) return false;
            try
            {
                // RowPitch is the GPU stride, which is almost never width*4.
                int rowBytes = _crop.Width * 4;
                for (int y = 0; y < _crop.Height; y++)
                {
                    Marshal.Copy(mapped.pData + y * (int)mapped.RowPitch, dest, y * rowBytes, rowBytes);
                }
            }
            finally { _context.Unmap(_stagingPtr, 0); }

            return true;
        }
        finally
        {
            if (texPtr != IntPtr.Zero) Marshal.Release(texPtr);
            if (access != null) Marshal.ReleaseComObject(access);
            Marshal.Release(surfaceUnk);
        }
    }

    private byte[] Rent() =>
        _free.TryTake(out var b) && b.Length == FrameBytes ? b : new byte[FrameBytes];

    private void WriterLoop()
    {
        try
        {
            foreach (var buf in _queue.GetConsumingEnumerable())
            {
                try
                {
                    _sink!.Write(buf, 0, buf.Length);
                    if (Interlocked.Increment(ref _written) == 1)
                    {
                        try { FirstFrameWritten?.Invoke(SystemAudio.Now100ns()); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    // ffmpeg went away; nothing useful left to do on this thread.
                    if (!_stopping) Log.Write("wgc: pipe write failed: " + ex.Message);
                    return;
                }
                finally { _free.Add(buf); }
            }
            try { _sink!.Flush(); } catch { }
        }
        catch (Exception ex)
        {
            if (!_stopping) Log.Write("wgc: writer loop failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Throws away what is still queued (counted), then closes the pipe. ffmpeg treats EOF on the
    /// rawvideo input as end of stream and finalises the container, which is the job "q" on
    /// stdin does for the ddagrab profiles. stdin is the video here, so "q" must not be sent.
    /// </summary>
    public void StopAndClosePipe(int drainTimeoutMs = 1500)
    {
        _stopping = true;

        ComInvoke(() =>
        {
            lock (_gate)
            {
                try { if (_pool != null) _pool.FrameArrived -= OnFrameArrived; } catch { }
                try { _session?.Dispose(); } catch { }
                _session = null;
            }
        });

        // Throw the backlog away rather than draining it. The queue holds up to 8 frames, and
        // at 3440x1440 that is 158 MB to push through a pipe that is already the bottleneck -
        // seconds of delay after the key was pressed, to append video from before the stop.
        // Whatever is already queued is by definition not wanted.
        while (_queue.TryTake(out var stale)) { _discardedAtStop++; _free.Add(stale); }
        try { _queue.CompleteAdding(); } catch { }

        // The writer may be mid-write and blocked on a full pipe; give it a moment, then close
        // regardless. A blocked write dies with the stream, which the writer loop expects.
        try { _writer?.Join(drainTimeoutMs); } catch { }
        try { _sink?.Flush(); } catch { }
        try { _sink?.Close(); } catch { }
    }

    public string StatsLine()
    {
        double secs = Math.Max(0.001, (DateTime.UtcNow - _startedUtc).TotalSeconds);
        return $"wgc {Width}x{Height} {PixelFormat}: {FramesCaptured} captured, {FramesWritten} written, " +
               $"{FramesDropped} dropped (pipe backed up), {FramesSkippedEarly} skipped (over rate), " +
               $"{SizeMismatches} size mismatches, " +
               (_readbackFailed > 0 ? $"{_readbackFailed} failed readbacks, " : "") +
               (_discardedAtStop > 0 ? $"{_discardedAtStop} discarded at stop, " : "") +
               $"{FramesCaptured / secs:F1} fps over {secs:F1}s";
    }

    public void Dispose()
    {
        _stopping = true;
        try { _queue.CompleteAdding(); } catch { }
        try { _writer?.Join(1000); } catch { }

        // Released on the thread that created them, for the same reason they are created there.
        ComInvoke(() =>
        {
            try { _converter?.Dispose(); } catch { }
            _converter = null;
            try { _session?.Dispose(); } catch { }
            try { _pool?.Dispose(); } catch { }
            // The projection holds a reference on the D3D11 device: merely dropped, it keeps
            // the whole device - driver memory and threads - alive until a finalizer runs,
            // once per recording and once per screenshot.
            try { _winrtDevice?.Dispose(); } catch { }
            _session = null; _pool = null; _item = null; _winrtDevice = null;

            if (_stagingPtr != IntPtr.Zero) { Marshal.Release(_stagingPtr); _stagingPtr = IntPtr.Zero; }
            if (_context != null) { try { Marshal.ReleaseComObject(_context); } catch { } _context = null; }
            if (_device != null) { try { Marshal.ReleaseComObject(_device); } catch { } _device = null; }
            if (_contextPtr != IntPtr.Zero) { Marshal.Release(_contextPtr); _contextPtr = IntPtr.Zero; }
            if (_devicePtr != IntPtr.Zero) { Marshal.Release(_devicePtr); _devicePtr = IntPtr.Zero; }
        });

        StopComThread();
        try { _queue.Dispose(); } catch { }

        // Up to nine frame-sized buffers (20 MB each at 3440x1440) would otherwise sit on the
        // large object heap until the next gen2 collection.
        while (_free.TryTake(out _)) { }
    }
}
