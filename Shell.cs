using System;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

/// Windows calls that .NET Framework does not wrap.
static class Shell
{
    [DllImport("kernel32")] static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32")] static extern bool SetProcessMitigationPolicy(int policy, ref uint flags, IntPtr size);

    /// Limits what an attacker could do even with a bug in this app or in Windows' own parsers.
    public static void Harden()
    {
        SetDefaultDllDirectories(0x800);   // load DLLs from System32, never from beside the .exe
        Set(6, 1);                         // no legacy add-ons injected into this process
        Set(10, 7);                        // no DLLs from network shares or low-trust locations
    }

    /// From here on this process can never start another program. It cannot be undone.
    public static void BlockChildren() { Set(13, 1); }

    static void Set(int policy, uint flags) { SetProcessMitigationPolicy(policy, ref flags, (IntPtr)4); }

    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern IntPtr ILCreateFromPath(string path);
    [DllImport("shell32")] static extern void ILFree(IntPtr item);
    [DllImport("shell32")] static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr items, uint flags);

    /// Asks the running Explorer to show the file, without starting a program ourselves.
    public static void ShowInFolder(string path)
    {
        var item = ILCreateFromPath(path);
        if (item == IntPtr.Zero) throw new System.IO.FileNotFoundException("This file was moved or deleted.");
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
        finally { ILFree(item); }
    }

    /// The modern Windows folder picker. Returns null if cancelled.
    public static string PickFolder(IntPtr owner)
    {
        var dialog = (IFileDialog)new FileOpenDialog();
        dialog.SetOptions(0x20 | 0x40); // pick folders, real file system only
        if (dialog.Show(owner) != 0) return null;
        IShellItem item;
        dialog.GetResult(out item);
        string path;
        item.GetDisplayName(0x80058000, out path);
        return path;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")] class FileOpenDialog { }

    // Only the methods used have real signatures; the others hold their place in the table.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
        void SetOptions(uint options);
        void GetOptions(); void SetDefaultFolder(); void SetFolder(); void GetFolder(); void GetCurrentSelection();
        void SetFileName(); void GetFileName(); void SetTitle(); void SetOkButtonLabel(); void SetFileNameLabel();
        void GetResult(out IShellItem item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler(); void GetParent();
        void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }
}
