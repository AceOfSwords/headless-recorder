using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// System audio, captured here with WASAPI loopback and handed to ffmpeg through a named pipe
/// as raw 32-bit float PCM. This replaces the virtual-audio-capturer DirectShow device, and
/// with it a 58 MB third-party install, an admin prompt and an unsigned-installer warning.
///
/// The reason it exists is a bug that device could not avoid. ffmpeg keeps audio close to
/// video in the file, so whenever the video side lags - x264 holding ~20 frames for lookahead,
/// or a static window producing a frame every few seconds - it stops reading audio for a
/// while. The dshow device buffers about 15 s and starts dropping at ~62%, so after ten
/// seconds the recording lost a quarter to a half of every second: audio that "speeds up as
/// time goes on". Here the only buffer is ours, it never drops (it would take two minutes of
/// stall to reach the cap, and that is logged), and the audio is timed by counting samples
/// rather than by when packets happened to be read, so it cannot drift away from the video.
///
/// The timeline. Loopback delivers nothing at all while nothing is playing, and packets carry
/// the QPC time of their first sample. Every sample therefore has a place on one clock:
/// sample n is at T0 + n / rate, where T0 is when ffmpeg read the first video frame (that is
/// what it dates as video time zero). Packets are placed by their timestamp, silence fills
/// what the device did not send, and anything from before T0 is cut. A device that goes away
/// mid-recording - headphones unplugged - just becomes silence until it can be reopened.
/// </summary>
internal sealed class SystemAudio : IDisposable
{
    // ---- WASAPI, declared flat in vtable order like every other COM interface here ----

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
                                   [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity,
                                     IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags,
                                    out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    private static readonly Guid ClsidDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid SubtypeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private const int eRender = 0, eConsole = 0, ClsctxAll = 0x17, SharedMode = 0;
    private const uint StreamflagsLoopback = 0x00020000;
    private const uint StreamflagsAutoConvertPcm = 0x80000000;
    private const uint StreamflagsSrcDefaultQuality = 0x08000000;
    private const uint BufferflagsSilent = 0x2, BufferflagsTimestampError = 0x4;
    private const int AudclntSBufferEmpty = 0x08890001;
    private const long BufferDuration100ns = 10_000_000;   // 1 s; drained every few ms

    /// <summary>What we ask Windows for. Anything else the device runs at is converted to this.</summary>
    private const int WantRate = 48000, WantChannels = 2;

    // ---- the timeline ----

    /// <summary>
    /// How far behind "now" silence is filled while nothing is arriving. Loopback packets
    /// arrive 10-30 ms after the sound; filling closer than this would race the next real
    /// packet and cut its start off.
    /// </summary>
    private const long IdleMargin100ns = 1_500_000;   // 150 ms

    /// <summary>
    /// A packet this far from where the timeline expects it is moved there with silence or a
    /// trim. Inside it, packets are just appended: timestamp jitter is not a gap.
    /// </summary>
    private const double Tolerance = 0.020;

    /// <summary>The queue never drops below this; reaching it means ffmpeg stalled for minutes.</summary>
    private const int QueueCapSeconds = 120;

    private static int _pipeCounter;

    public string PipePath { get; }
    public int SampleRate { get; private set; } = WantRate;
    public int Channels { get; private set; } = WantChannels;

    /// <summary>For the log: what the device is and what it was converted from.</summary>
    public string Description { get; private set; } = "silence";

    private readonly bool _live;
    private readonly bool _zeroOnConnect;
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<float[]> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly List<(long Qpc, float[] Data, bool TimestampOk)> _preroll = [];
    private Thread? _captureThread, _writerThread;

    private IAudioClient? _client;
    private IAudioCaptureClient? _captureClient;
    private bool _inputIsFloat;
    private bool _formatFixed;   // SampleRate and Channels are promised to ffmpeg once set
    private int _inputChannels;

    private long _t0;            // 100 ns QPC; 0 until known
    private long _connectedAt;   // 100 ns QPC; 0 until ffmpeg opened the pipe
    private long _emitted;       // frames placed on the timeline so far
    private volatile bool _stopRequested;
    private volatile bool _captureEnded;
    private bool _disposed;

    // Stats, all in frames unless named otherwise.
    private long _fromDevice, _silenceFilled, _trimmed, _queued, _queuedPeak, _droppedQueueCap;
    private int _gapFills, _deviceLosses;

    private SystemAudio(bool live, bool zeroOnConnect)
    {
        _live = live;
        _zeroOnConnect = zeroOnConnect;
        var name = $"{AppInfo.Name}-audio-{Environment.ProcessId}-{Interlocked.Increment(ref _pipeCounter)}";
        PipePath = @"\\.\pipe\" + name;
        _pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                                          PipeOptions.Asynchronous, 0, 1 << 16);
    }

    /// <summary>The QPC clock in the 100 ns units WASAPI stamps packets with.</summary>
    public static long Now100ns()
    {
        long ts = Stopwatch.GetTimestamp();
        return Stopwatch.Frequency == 10_000_000 ? ts : (long)(ts * (10_000_000.0 / Stopwatch.Frequency));
    }

    /// <summary>
    /// Opens the default playback device in loopback and starts capturing, so SampleRate and
    /// Channels are known before ffmpeg's argv is built. Null, with the reason, if there is no
    /// device to capture or it will not open; the caller records without sound.
    /// </summary>
    /// <param name="zeroOnConnect">
    /// Start the timeline when ffmpeg opens the pipe, for profiles where ffmpeg captures the
    /// video itself and there is no first frame of ours to line up with.
    /// </param>
    public static SystemAudio? TryStart(bool zeroOnConnect, out string? error)
    {
        var a = new SystemAudio(live: true, zeroOnConnect);
        var ready = new ManualResetEventSlim(false);
        string? initError = null;

        a._captureThread = new Thread(() =>
        {
            initError = a.OpenDevice();
            ready.Set();
            if (initError == null) a.CaptureLoop();
        })
        { IsBackground = true, Name = "audio-capture", Priority = ThreadPriority.AboveNormal };
        a._captureThread.Start();

        if (!ready.Wait(5000)) initError = "the audio device did not open within 5 s";
        ready.Dispose();
        if (initError != null)
        {
            a._stopRequested = true;
            a.Dispose();
            error = initError;
            return null;
        }

        a.StartWriter();
        error = null;
        return a;
    }

    /// <summary>
    /// A pipe that carries only silence, timed from when ffmpeg opens it. For dry runs, which
    /// must exercise a profile's argv without depending on the sound card.
    /// </summary>
    public static SystemAudio StartSilence()
    {
        var a = new SystemAudio(live: false, zeroOnConnect: true);
        a._captureThread = new Thread(a.CaptureLoop) { IsBackground = true, Name = "audio-silence" };
        a._captureThread.Start();
        a.StartWriter();
        return a;
    }

    /// <summary>Opens and closes the device, for --check. Null on success.</summary>
    public static string? Probe(out string description)
    {
        var a = TryStart(zeroOnConnect: true, out var err);
        description = a?.Description ?? string.Empty;
        a?.Dispose();
        return err;
    }

    /// <summary>Time zero, from the video side. Only the first call counts.</summary>
    public void SetTimeZero(long qpc100ns) => Interlocked.CompareExchange(ref _t0, qpc100ns, 0);

    /// <summary>
    /// Stops taking new audio, now: the timeline is filled up to this moment and then ends,
    /// and the pipe is closed once ffmpeg has read what is queued. Called before the stop
    /// knock plays, which is what keeps the knock out of the recording.
    /// </summary>
    public void StopCapture()
    {
        if (_stopRequested) return;
        _stopRequested = true;
        _captureThread?.Join(1000);
    }

    public string StatsLine()
    {
        double r = SampleRate;
        return $"audio {Description}: {_emitted / r:F1}s written ({_fromDevice / r:F1}s from the device, " +
               $"{_silenceFilled / r:F1}s silence filled, {_gapFills} gaps fixed, {_trimmed / r:F2}s trimmed), " +
               $"queue peak {_queuedPeak / r:F2}s, {_droppedQueueCap / r:F1}s dropped at the cap, " +
               $"{_deviceLosses} device losses";
    }

    // ---- device ----

    /// <summary>Runs on the capture thread, which is MTA, so the COM objects live there.</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2072",
        Justification = "The CLSID resolves to the MMDevice enumerator, which is activated by the " +
                        "COM runtime rather than by managed reflection over its members; the " +
                        "interfaces are rooted by ILLink.Descriptors.xml (the whole assembly).")]
    private string? OpenDevice()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidDeviceEnumerator);
            if (type == null || Activator.CreateInstance(type) is not IMMDeviceEnumerator en)
                return "the Windows audio device list is not available";
            try
            {
                int hr = en.GetDefaultAudioEndpoint(eRender, eConsole, out var device);
                if (hr < 0 || device == null) return $"no playback device to capture (0x{hr:X8})";
                try { return OpenClient(device, first: !_formatFixed); }
                finally { Marshal.ReleaseComObject(device); }
            }
            finally { Marshal.ReleaseComObject(en); }
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Asks for 48 kHz float stereo and lets Windows convert whatever the device runs at.
    /// If the audio engine will not convert in loopback, falls back to the device's own mix
    /// format - which on a reopen must match the first one, since a running stream cannot
    /// change rate or channel count under ffmpeg.
    /// </summary>
    private string? OpenClient(IMMDevice device, bool first)
    {
        IntPtr want = MakeFloatFormat(WantRate, WantChannels);
        try
        {
            var client = Activate(device);
            int hr = client.Initialize(SharedMode,
                                       StreamflagsLoopback | StreamflagsAutoConvertPcm | StreamflagsSrcDefaultQuality,
                                       BufferDuration100ns, 0, want, IntPtr.Zero);
            if (hr >= 0 && (first || (SampleRate == WantRate && Channels == WantChannels)))
            {
                _inputIsFloat = true;
                _inputChannels = WantChannels;
                if (first) { SampleRate = WantRate; Channels = WantChannels; }
                if (first) Description = $"{WantRate} Hz {WantChannels}ch float" + DescribeMix(client);
                return StartClient(client);
            }
            Marshal.ReleaseComObject(client);

            // A failed Initialize leaves the client unusable; take a fresh one.
            client = Activate(device);
            hr = client.GetMixFormat(out IntPtr mix);
            if (hr < 0) { Marshal.ReleaseComObject(client); return $"could not read the mix format (0x{hr:X8})"; }
            try
            {
                var (rate, channels, isFloat, bits) = ReadFormat(mix);
                if (!(isFloat && bits == 32) && !(!isFloat && bits == 16))
                {
                    Marshal.ReleaseComObject(client);
                    return $"unsupported mix format ({bits}-bit {(isFloat ? "float" : "integer")})";
                }
                if (!first && (rate != SampleRate || channels != Channels))
                {
                    Marshal.ReleaseComObject(client);
                    return $"the device now runs at {rate} Hz {channels}ch, not {SampleRate} Hz {Channels}ch";
                }
                hr = client.Initialize(SharedMode, StreamflagsLoopback, BufferDuration100ns, 0, mix, IntPtr.Zero);
                if (hr < 0) { Marshal.ReleaseComObject(client); return $"loopback would not start (0x{hr:X8})"; }
                _inputIsFloat = isFloat;
                _inputChannels = channels;
                if (first)
                {
                    SampleRate = rate;
                    Channels = channels;
                    Description = $"{rate} Hz {channels}ch {(isFloat ? "float" : "16-bit")} (device format)";
                }
                return StartClient(client);
            }
            finally { Marshal.FreeCoTaskMem(mix); }
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally { Marshal.FreeCoTaskMem(want); }
    }

    private static IAudioClient Activate(IMMDevice device)
    {
        var iid = IidAudioClient;
        int hr = device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var o);
        if (hr < 0 || o is not IAudioClient client)
            throw new InvalidOperationException($"could not activate the audio client (0x{hr:X8})");
        return client;
    }

    private string? StartClient(IAudioClient client)
    {
        var iid = IidCaptureClient;
        int hr = client.GetService(ref iid, out var o);
        if (hr < 0 || o is not IAudioCaptureClient capture)
        {
            Marshal.ReleaseComObject(client);
            return $"could not get the capture service (0x{hr:X8})";
        }
        hr = client.Start();
        if (hr < 0)
        {
            Marshal.ReleaseComObject(capture);
            Marshal.ReleaseComObject(client);
            return $"loopback capture would not start (0x{hr:X8})";
        }
        _client = client;
        _captureClient = capture;
        _formatFixed = true;
        return null;
    }

    private static string DescribeMix(IAudioClient client)
    {
        try
        {
            if (client.GetMixFormat(out IntPtr mix) < 0) return string.Empty;
            try
            {
                var (rate, channels, isFloat, bits) = ReadFormat(mix);
                return rate == WantRate && channels == WantChannels && isFloat && bits == 32
                    ? string.Empty
                    : $" (converted from {rate} Hz {channels}ch {bits}-bit)";
            }
            finally { Marshal.FreeCoTaskMem(mix); }
        }
        catch { return string.Empty; }
    }

    private void ReleaseDevice()
    {
        try { _client?.Stop(); } catch { }
        if (_captureClient != null) { try { Marshal.ReleaseComObject(_captureClient); } catch { } }
        if (_client != null) { try { Marshal.ReleaseComObject(_client); } catch { } }
        _captureClient = null;
        _client = null;
    }

    /// <summary>WAVEFORMATEXTENSIBLE for interleaved 32-bit float, front left and right.</summary>
    private static IntPtr MakeFloatFormat(int rate, int channels)
    {
        IntPtr p = Marshal.AllocCoTaskMem(40);
        Marshal.WriteInt16(p, 0, unchecked((short)0xFFFE));     // WAVE_FORMAT_EXTENSIBLE
        Marshal.WriteInt16(p, 2, (short)channels);
        Marshal.WriteInt32(p, 4, rate);
        Marshal.WriteInt32(p, 8, rate * channels * 4);           // bytes per second
        Marshal.WriteInt16(p, 12, (short)(channels * 4));        // block align
        Marshal.WriteInt16(p, 14, 32);                           // bits per sample
        Marshal.WriteInt16(p, 16, 22);                           // extension size
        Marshal.WriteInt16(p, 18, 32);                           // valid bits
        Marshal.WriteInt32(p, 20, channels == 2 ? 0x3 : 0);      // SPEAKER_FRONT_LEFT | RIGHT
        Marshal.Copy(SubtypeFloat.ToByteArray(), 0, p + 24, 16);
        return p;
    }

    private static (int Rate, int Channels, bool IsFloat, int Bits) ReadFormat(IntPtr p)
    {
        int tag = (ushort)Marshal.ReadInt16(p, 0);
        int channels = (ushort)Marshal.ReadInt16(p, 2);
        int rate = Marshal.ReadInt32(p, 4);
        int bits = (ushort)Marshal.ReadInt16(p, 14);
        bool isFloat = tag == 3;   // WAVE_FORMAT_IEEE_FLOAT
        if (tag == 0xFFFE)
        {
            var sub = new byte[16];
            Marshal.Copy(p + 24, sub, 0, 16);
            var g = new Guid(sub);
            isFloat = g == SubtypeFloat;
            if (!isFloat && g != SubtypePcm) bits = -1;   // something we do not convert
        }
        return (rate, channels, isFloat, bits);
    }

    // ---- capture thread ----

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private void CaptureLoop()
    {
        long nextReopen = 0;
        bool reportedLoss = false;

        // Latency matters more than it looks. ffmpeg 7 keeps its inputs within ~100 ms of each
        // other and pauses reading whichever runs ahead; audio that arrives late eats into
        // that margin, and the input it pauses then is the VIDEO pipe, whose 8-frame queue
        // overflows into dropped frames. Sleep at the default 15.6 ms timer resolution would
        // add up to 16 ms to every packet, so the resolution is raised while a capture runs.
        // (The large drop seen in testing turned out to be ffmpeg's start-up probe - see
        // -probesize in headless-recorder.yaml - but this keeps the steady state well inside the margin.)
        bool fineTimer = timeBeginPeriod(1) == 0;
        try
        {
            while (!_stopRequested)
            {
                long now = Now100ns();
                CheckTimeZeroFallback(now);

                if (_live)
                {
                    if (_captureClient == null && now >= nextReopen)
                    {
                        nextReopen = now + 10_000_000;
                        if (OpenDevice() == null)
                        {
                            Log.Write("audio: capture device is back");
                            reportedLoss = false;
                        }
                    }
                    if (_captureClient != null && !DrainPackets())
                    {
                        ReleaseDevice();
                        _deviceLosses++;
                        if (!reportedLoss)
                            Log.Write("audio: the playback device went away; recording silence until it is back");
                        reportedLoss = true;
                        nextReopen = now + 10_000_000;
                    }
                }

                if (Volatile.Read(ref _t0) != 0)
                {
                    FlushPreroll();
                    FillSilenceTo(Now100ns() - (_live ? IdleMargin100ns : 200_000));
                }
                Thread.Sleep(1);
            }

            // The end of the timeline is the moment StopCapture was called.
            long end = Now100ns();
            if (_live && _captureClient != null) DrainPackets();
            if (Volatile.Read(ref _t0) != 0)
            {
                FlushPreroll();
                FillSilenceTo(end);
            }
        }
        catch (Exception ex)
        {
            Log.Write("audio: capture loop failed: " + ex.Message);
        }
        finally
        {
            if (fineTimer) _ = timeEndPeriod(1);
            ReleaseDevice();
            _captureEnded = true;
            _signal.Release();
        }
    }

    /// <summary>
    /// If ffmpeg has opened the pipe but no video frame has given us a time zero three
    /// seconds later, start from the connection rather than hold the audio back forever.
    /// </summary>
    private void CheckTimeZeroFallback(long now)
    {
        long connected = Volatile.Read(ref _connectedAt);
        if (connected == 0 || Volatile.Read(ref _t0) != 0) return;
        if (_zeroOnConnect) { SetTimeZero(connected); return; }
        if (now - connected > 30_000_000)
        {
            SetTimeZero(connected);
            Log.Write("audio: no video frame within 3 s of ffmpeg opening the audio; " +
                      "timing the audio from that moment instead");
        }
    }

    /// <summary>Reads every packet waiting. False if the device has gone.</summary>
    private bool DrainPackets()
    {
        var capture = _captureClient!;
        while (true)
        {
            int hr = capture.GetNextPacketSize(out uint pending);
            if (hr < 0) return false;
            if (pending == 0) return true;

            hr = capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out ulong qpc);
            if (hr < 0) return false;
            if (hr == AudclntSBufferEmpty || frames == 0) return true;

            var samples = new float[frames * Channels];
            try
            {
                if ((flags & BufferflagsSilent) == 0) Convert(data, (int)frames, samples);
            }
            finally { capture.ReleaseBuffer(frames); }

            _fromDevice += frames;
            OnPacket((long)qpc, samples, (flags & BufferflagsTimestampError) == 0);
        }
    }

    private void Convert(IntPtr data, int frames, float[] dest)
    {
        int n = frames * _inputChannels;
        if (_inputIsFloat)
        {
            Marshal.Copy(data, dest, 0, n);
            return;
        }
        var pcm = new short[n];
        Marshal.Copy(data, pcm, 0, n);
        for (int i = 0; i < n; i++) dest[i] = pcm[i] / 32768f;
    }

    private void OnPacket(long qpc, float[] samples, bool timestampOk)
    {
        if (Volatile.Read(ref _t0) == 0)
        {
            // Before time zero: keep the last few seconds, to be cut at T0 when it arrives.
            _preroll.Add((qpc, samples, timestampOk));
            long horizon = qpc - 50_000_000;
            int old = _preroll.FindIndex(p => p.Qpc >= horizon);
            if (old > 0) _preroll.RemoveRange(0, old);
            return;
        }
        Place(qpc, samples, timestampOk);
    }

    private void FlushPreroll()
    {
        if (_preroll.Count == 0) return;
        foreach (var (qpc, data, ok) in _preroll) Place(qpc, data, ok);
        _preroll.Clear();
    }

    /// <summary>Puts a packet where its timestamp says it belongs on the timeline.</summary>
    private void Place(long qpc, float[] samples, bool timestampOk)
    {
        int ch = Channels;
        long frames = samples.Length / ch;
        long t0 = Volatile.Read(ref _t0);
        long start = timestampOk ? (long)Math.Round((qpc - t0) * (double)SampleRate / 1e7) : _emitted;
        long tol = (long)(Tolerance * SampleRate);

        if (start + frames <= _emitted)
        {
            _trimmed += frames;   // entirely before T0, or before what is already written
            return;
        }
        if (start > _emitted + tol)
        {
            long gap = start - _emitted;
            AppendSilence(gap);
            _silenceFilled += gap;
            if (_emitted - gap > 0) _gapFills++;   // a gap at the very start is just "no sound yet"
        }
        else if (start < _emitted - tol)
        {
            int skip = (int)(_emitted - start);
            _trimmed += skip;
            samples = samples.AsSpan(skip * ch).ToArray();
        }
        Append(samples);
    }

    private void FillSilenceTo(long qpc100ns)
    {
        long t0 = Volatile.Read(ref _t0);
        long target = (long)((qpc100ns - t0) * (double)SampleRate / 1e7);
        if (target <= _emitted) return;
        long n = target - _emitted;
        AppendSilence(n);
        _silenceFilled += n;
    }

    private void AppendSilence(long frames)
    {
        const int Chunk = 4800;
        while (frames > 0)
        {
            int n = (int)Math.Min(frames, Chunk);
            Append(new float[n * Channels]);
            frames -= n;
        }
    }

    private void Append(float[] samples)
    {
        long frames = samples.Length / Channels;
        _emitted += frames;
        _queue.Enqueue(samples);
        long queued = Interlocked.Add(ref _queued, frames);
        if (queued > _queuedPeak) _queuedPeak = queued;

        // Only ever reached if ffmpeg stopped reading for minutes; say so rather than grow.
        while (queued > (long)QueueCapSeconds * SampleRate && _queue.TryDequeue(out var old))
        {
            long f = old.Length / Channels;
            queued = Interlocked.Add(ref _queued, -f);
            if (_droppedQueueCap == 0) Log.Write($"audio: ffmpeg has not read audio for {QueueCapSeconds}s; dropping the oldest");
            _droppedQueueCap += f;
        }
        _signal.Release();
    }

    // ---- writer thread ----

    private void StartWriter()
    {
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "audio-writer" };
        _writerThread.Start();
    }

    private void WriterLoop()
    {
        try
        {
            try { _pipe.WaitForConnectionAsync(_cts.Token).GetAwaiter().GetResult(); }
            catch { return; }   // disposed before ffmpeg ever opened it
            Volatile.Write(ref _connectedAt, Now100ns());

            while (true)
            {
                if (_queue.TryDequeue(out var chunk))
                {
                    Interlocked.Add(ref _queued, -(chunk.Length / Channels));
                    _pipe.Write(MemoryMarshal.AsBytes(chunk.AsSpan()));
                    continue;
                }
                if (_captureEnded && _queue.IsEmpty) break;
                _signal.Wait(50);
            }

            // Wait until ffmpeg has read the last of it: closing a named pipe can discard
            // what is still in its buffer, and that would be the end of the recording.
            try { _pipe.Flush(); } catch { }
        }
        catch (Exception ex)
        {
            // ffmpeg exited or was stopped; nothing left to deliver.
            if (_live && !_disposed && !_stopRequested) Log.Write("audio: pipe write failed: " + ex.Message);
        }
        finally
        {
            try { _pipe.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _stopRequested = true;
        _captureThread?.Join(2000);
        _disposed = true;
        _cts.Cancel();
        // The writer ends on its own once the queue is empty; if ffmpeg is gone it ends on
        // the broken pipe. Closing the pipe here covers a writer still waiting to connect.
        bool writerDone = _writerThread == null || _writerThread.Join(2000);
        if (!writerDone)
        {
            try { _pipe.Dispose(); } catch { }
            writerDone = _writerThread!.Join(1000);
        }
        try { _pipe.Dispose(); } catch { }
        // The semaphore and token source hold no OS handle unless something asked for one;
        // only free them once nothing can still be waiting on them.
        if (writerDone) _cts.Dispose();
    }
}
