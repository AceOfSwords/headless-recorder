using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>A display as ddagrab sees it: an output index on the default DXGI adapter.</summary>
internal sealed record MonitorTarget(int OutputIndex, Rectangle Bounds, string DeviceName, IntPtr HMonitor);

/// <summary>
/// The output_idx that ddagrab takes indexes IDXGIOutput on the default adapter. That order
/// is NOT guaranteed to match Screen.AllScreens or EnumDisplayMonitors, so we ask DXGI
/// directly and match on the HMONITOR it reports back. Falls back to Screen order only if
/// DXGI is unavailable.
/// </summary>
internal static class Monitors
{
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public Win32.RECT DesktopCoordinates;
        [MarshalAs(UnmanagedType.Bool)] public bool AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    // Interfaces are declared flat, with base members repeated in vtable order, rather than
    // via C# interface inheritance, which does not guarantee COM vtable layout.
    [ComImport, Guid("7b7166ec-21c7-44ae-b21a-c9ae321ae369"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory
    {
        [PreserveSig] int SetPrivateData(ref Guid n, int s, IntPtr d);
        [PreserveSig] int SetPrivateDataInterface(ref Guid n, IntPtr u);
        [PreserveSig] int GetPrivateData(ref Guid n, ref int s, IntPtr d);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr p);
        [PreserveSig] int EnumAdapters(uint i, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter a);
        [PreserveSig] int MakeWindowAssociation(IntPtr hwnd, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr hwnd);
        [PreserveSig] int CreateSwapChain(IntPtr dev, IntPtr desc, out IntPtr sc);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr a);
    }

    [ComImport, Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter
    {
        [PreserveSig] int SetPrivateData(ref Guid n, int s, IntPtr d);
        [PreserveSig] int SetPrivateDataInterface(ref Guid n, IntPtr u);
        [PreserveSig] int GetPrivateData(ref Guid n, ref int s, IntPtr d);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr p);
        [PreserveSig] int EnumOutputs(uint i, [MarshalAs(UnmanagedType.Interface)] out IDXGIOutput o);
        [PreserveSig] int GetDesc(IntPtr desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid guid, out long umd);
    }

    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIOutput
    {
        [PreserveSig] int SetPrivateData(ref Guid n, int s, IntPtr d);
        [PreserveSig] int SetPrivateDataInterface(ref Guid n, IntPtr u);
        [PreserveSig] int GetPrivateData(ref Guid n, ref int s, IntPtr d);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr p);
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC desc);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory f);

    private static List<MonitorTarget>? _cache;

    public static IReadOnlyList<MonitorTarget> All => _cache ??= Enumerate();

    public static void Refresh() => _cache = null;

    public static string LastSource { get; private set; } = "unknown";

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2050",
        Justification = "The DXGI interfaces are rooted by ILLink.Descriptors.xml and this path " +
                        "is verified end to end by 'headless-recorder --check', which prints 'via dxgi' " +
                        "only when the vtable calls actually succeeded.")]
    private static List<MonitorTarget> Enumerate()
    {
        var list = new List<MonitorTarget>();
        try
        {
            var iid = typeof(IDXGIFactory).GUID;
            int hr = CreateDXGIFactory(ref iid, out var factory);
            if (hr >= 0 && factory != null)
            {
                if (factory.EnumAdapters(0, out var adapter) >= 0 && adapter != null)
                {
                    for (uint i = 0; ; i++)
                    {
                        int ehr = adapter.EnumOutputs(i, out var output);
                        if (ehr < 0 || output == null) break;
                        if (output.GetDesc(out var d) >= 0 && d.AttachedToDesktop)
                        {
                            list.Add(new MonitorTarget((int)i, d.DesktopCoordinates.ToRectangle(),
                                                       d.DeviceName ?? "", d.Monitor));
                        }
                        Marshal.ReleaseComObject(output);
                    }
                    Marshal.ReleaseComObject(adapter);
                }
                Marshal.ReleaseComObject(factory);
            }
        }
        catch (Exception ex)
        {
            // Worth a line rather than a silent fallback: the fallback uses a DIFFERENT display
            // ordering, so ddagrab can end up recording the wrong monitor and nothing says why.
            Log.Write("monitors: DXGI enumeration failed, falling back to screen order: " + ex.GetType().Name + ": " + ex.Message);
            list.Clear();
        }

        if (list.Count > 0)
        {
            LastSource = "dxgi";
            return list;
        }

        // Fallback: assume EnumDisplayMonitors order matches DXGI output order. Usually true
        // on a single-GPU machine, but this is the path most likely to need a tweak.
        LastSource = "screen-order (dxgi unavailable)";
        var screens = Native.AllMonitors();
        for (int i = 0; i < screens.Count; i++)
        {
            var r = Win32.RECT.From(screens[i].Bounds);
            list.Add(new MonitorTarget(i, screens[i].Bounds, screens[i].Device,
                                      Win32.MonitorFromRect(ref r, Win32.MONITOR_DEFAULTTONEAREST)));
        }
        return list;
    }

    /// <summary>Which display a virtual-desktop rectangle belongs to.</summary>
    public static MonitorTarget ForRect(Rectangle virtualRect)
    {
        var r = Win32.RECT.From(virtualRect);
        var h = Win32.MonitorFromRect(ref r, Win32.MONITOR_DEFAULTTONEAREST);

        var byHandle = All.FirstOrDefault(m => m.HMonitor == h);
        if (byHandle != null) return byHandle;

        // HMONITOR mismatch: fall back to whichever display contains the centre.
        var c = new Point(virtualRect.Left + virtualRect.Width / 2, virtualRect.Top + virtualRect.Height / 2);
        return All.FirstOrDefault(m => m.Bounds.Contains(c)) ?? All[0];
    }

    public static MonitorTarget ByIndex(int outputIndex) =>
        All.FirstOrDefault(m => m.OutputIndex == outputIndex) ?? All[0];
}
