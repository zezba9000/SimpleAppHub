using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace SimpleAppHub.Services;

internal sealed partial class AppMenuShortcuts
{
    private const string DescriptionPrefix = "SimpleAppHub slot: ";

    [SupportedOSPlatform("windows")]
    private static void WriteShellLink(string path, string slot, string launch, string id)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            // Set the actual filesystem object, not a command line or an expandable
            // environment string. A filename can literally contain e.g. "%TEMP%".
            Marshal.ThrowExceptionForHR(SHParseDisplayName(launch, IntPtr.Zero, out var item, 0, out _));
            try { link.SetIDList(item); }
            finally { Marshal.FreeCoTaskMem(item); }
            link.SetWorkingDirectory(slot);
            link.SetDescription(DescriptionPrefix + id);
            ((IPersistFile)link).Save(path, false);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [SupportedOSPlatform("windows")]
    private static bool OwnsShellLink(string path, string id)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(path, 0 /* STGM_READ */);
            var description = new StringBuilder(260);
            link.GetDescription(description, description.Capacity);
            return description.ToString() == DescriptionPrefix + id;
        }
        catch (COMException) { return false; } // Includes unrelated or malformed .lnk files.
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item,
        uint attributesIn, out uint attributesOut);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    // IShellLinkW vtable through SetWorkingDirectory, in native method order.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(IntPtr buffer, int length, IntPtr findData, uint flags);
        void GetIDList(out IntPtr item);
        void SetIDList(IntPtr item);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory(IntPtr buffer, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
    }
}
