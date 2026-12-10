using SimpleAppHub.Plugin;

namespace SimpleAppHub.Services;

// Reads only the slot described by the install record; does not need the original source or a shortcut.
internal static partial class InstalledIcons
{
    private const int ImageLimit = 1024 * 1024, MetadataLimit = 128 * 1024, IconSide = 64;

    internal static byte[]? Read(InstalledApp app, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!Path.IsPathFullyQualified(app.LaunchFile)) return null;
            string slot = Path.GetFullPath(Path.Combine(app.Root, InstallerFiles.Component(app.Name),
                InstallerFiles.Component(app.FolderName)));
            string launch = Path.GetFullPath(app.LaunchFile);
            if (!LocalFile(slot, launch)) return null;
            byte[]? result;
            if (launch.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                try { result = ReadExe(launch); }
                catch (BadImageFormatException) { result = null; }
                // Some portable builds put launcher artwork beside the EXE instead of in its resources.
                foreach (var extension in new[] { ".ico", ".png" })
                {
                    if (result != null) break;
                    if (ReadFile(slot, Path.ChangeExtension(launch, extension), ImageLimit) is { } bytes)
                        result = IconRaster.ToSmallPng(bytes);
                }
            }
            else if (FindBundle(slot, launch) is { } bundle)
                result = ReadBundle(slot, bundle, token);
            else
                result = ReadNamedIcon(slot, launch, app.AppId, token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or BadImageFormatException or System.Xml.XmlException or NotSupportedException
            or OverflowException or DllNotFoundException or EntryPointNotFoundException)
        {
            // A missing file, uninstall in progress or malformed optional resource isn't a broken install.
            return null;
        }
    }

    private static bool Inside(string slot, string path)
    {
        var relative = Path.GetRelativePath(slot, path);
        return !Path.IsPathRooted(relative) && relative != "." && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool LocalFile(string slot, string path)
    {
        if (!Inside(slot, path)) return false;
        InstallerFiles.RejectLinks(path);
        return File.Exists(path);
    }

    private static byte[]? ReadFile(string slot, string path, int limit)
    {
        // A FIFO or device is not an image. Reject zero-length entries before opening one;
        // after open, check the handle's current size too (an update may have swapped the slot).
        if (!LocalFile(slot, path) || new FileInfo(path).Length <= 0) return null;
        using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length <= 0 || length > limit) return null;
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static int FrameRank(int side) => side >= IconSide ? side - IconSide : 2048 - side;

    private static bool IsPng(ReadOnlySpan<byte> data) =>
        data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
}
