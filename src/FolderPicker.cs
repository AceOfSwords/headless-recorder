using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// The "where should recordings go" folder chooser, replacing FolderBrowserDialog.
///
/// This is IFileOpenDialog in pick-folders mode - the modern Vista-era dialog, which is what
/// FolderBrowserDialog itself has used since .NET Core. SHBrowseForFolder would have been one
/// call instead of these five interfaces, but it is the old cramped tree view, and this dialog
/// is one of exactly two things the user ever sees.
///
/// Interfaces are declared flat, with inherited members repeated in vtable order, because C#
/// interface inheritance does not guarantee COM vtable layout.
/// </summary>
internal static class FolderPicker
{
    private const uint FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_PATHMUSTEXIST = 0x800;
    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private const int ERROR_CANCELLED = unchecked((int)0x800704C7);

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr bc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint sigdn, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attribs);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        [PreserveSig] int SetFileTypes(uint count, IntPtr filters);
        [PreserveSig] int SetFileTypeIndex(uint index);
        [PreserveSig] int GetFileTypeIndex(out uint index);
        [PreserveSig] int Advise(IntPtr sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOptions(uint options);
        [PreserveSig] int GetOptions(out uint options);
        [PreserveSig] int SetDefaultFolder(IShellItem si);
        [PreserveSig] int SetFolder(IShellItem si);
        [PreserveSig] int GetFolder(out IShellItem si);
        [PreserveSig] int GetCurrentSelection(out IShellItem si);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int GetFileName(out IntPtr name);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        [PreserveSig] int GetResult(out IShellItem si);
        [PreserveSig] int AddPlace(IShellItem si, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string ext);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr filter);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path, IntPtr bc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr p);

    /// <summary>
    /// Returns the chosen folder, or null if the user cancelled or the dialog could not open.
    /// Cancelling is a legitimate answer everywhere this is used, so it is not an error.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2050:COM marshalling",
        Justification = "IShellItem and IFileDialog are rooted by ILLink.Descriptors.xml.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2072",
        Justification = "The CLSID resolves to the shell's COM class, which is activated by the " +
                        "COM runtime rather than by managed reflection over its members.")]
    public static string? Pick(string title, string? startAt, IntPtr owner = default)
    {
        try
        {
            var clsid = new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");   // FileOpenDialog
            var type = Type.GetTypeFromCLSID(clsid);
            if (type == null) return null;
            if (Activator.CreateInstance(type) is not IFileDialog dialog) return null;

            try
            {
                dialog.SetOptions(FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);
                dialog.SetTitle(title);

                if (!string.IsNullOrWhiteSpace(startAt) && Directory.Exists(startAt))
                {
                    var shellItemIid = typeof(IShellItem).GUID;
                    try
                    {
                        SHCreateItemFromParsingName(startAt, IntPtr.Zero, ref shellItemIid, out var start);
                        dialog.SetFolder(start);
                        Marshal.ReleaseComObject(start);
                    }
                    catch { /* a bad starting folder must not stop the dialog opening */ }
                }

                int hr = dialog.Show(owner);
                if (hr == ERROR_CANCELLED) return null;
                if (hr != 0) { Log.Write($"folder dialog failed (hr=0x{hr:X8})"); return null; }

                if (dialog.GetResult(out var result) != 0 || result == null) return null;
                try
                {
                    if (result.GetDisplayName(SIGDN_FILESYSPATH, out IntPtr name) != 0) return null;
                    try { return Marshal.PtrToStringUni(name); }
                    finally { CoTaskMemFree(name); }
                }
                finally { Marshal.ReleaseComObject(result); }
            }
            finally { Marshal.ReleaseComObject(dialog); }
        }
        catch (Exception ex)
        {
            Log.Write("folder dialog failed: " + ex.Message);
            return null;
        }
    }
}
