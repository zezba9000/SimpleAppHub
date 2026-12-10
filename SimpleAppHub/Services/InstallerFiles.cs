using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SimpleAppHub.Services;

internal static class InstallerFiles
{
    internal const string ReservedPrefix = ".simpleapphub-";
    internal const string Marker = ReservedPrefix + "install.json";

    internal static string Component(string value)
    {
        // Use the same portable naming rules for catalog data, zip entries and metadata.
        if (string.IsNullOrWhiteSpace(value) || value.EndsWith('.') || value.EndsWith(' ') ||
            value.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) ||
            value.StartsWith(ReservedPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Invalid path component: '{value}'.");

        string stem = value.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
             "0123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException($"Reserved device name: '{value}'.");
        return value;
    }

    internal static string RelativePath(string value) =>
        Path.Combine(value.Replace('\\', '/').Split('/').Select(Component).ToArray());

    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // Check ancestors first: checking only the final file misses directory junctions.
    internal static void RejectLinks(string fullPath)
    {
        var chain = new Stack<string>();
        for (string? p = fullPath; p != null; p = Path.GetDirectoryName(p))
            chain.Push(p);
        foreach (var p in chain)
            if (Attributes(p) is { } a && a.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Linked installation paths are not supported: '{p}'.");
    }

    internal static string ReadLaunch(string dir) => ReadOptionalLaunch(dir)
        ?? throw new InvalidDataException("A package launch target is missing from metadata.xml.");

    internal static string? ReadOptionalLaunch(string dir)
    {
        string manifest = Path.Combine(dir, "metadata.xml");
        RejectLinks(manifest);
        if (Attributes(manifest) == null) return null;
        using var file = File.OpenRead(manifest);
        using var reader = XmlReader.Create(file, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 1024 * 1024
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name == "metadata" && !root.Elements("launch").Any()) return null;
        if (root?.Name != "metadata" || root.Elements("launch").ToArray() is not [var launch] || launch.HasElements)
            throw new InvalidDataException("metadata.xml must contain one <metadata><launch> path.");
        return RelativePath(launch.Value.Trim());
    }

    // Install the payload directory itself rather than copying all its files up one by one.
    // A file (even a hidden one), a second entry, a link, or an app bundle is part of the layout.
    internal static string PayloadRoot(string stage, CancellationToken token)
    {
        var root = stage;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Directory.EnumerateFileSystemEntries(root).Take(2).ToArray() is not [var only] ||
                (File.GetAttributes(only) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                only.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                break;
            root = only;
        }
        if (root != stage && !OperatingSystem.IsWindows())
        {
            // A tar or ZIP wrapper can be read-only. We need to rename its child and
            // write the ownership marker at the new slot root, not change any payload files.
            foreach (var dir in new[] { Path.GetDirectoryName(root)!, root })
            {
                var mode = File.GetUnixFileMode(dir);
                File.SetUnixFileMode(dir, mode | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        return root;
    }

    [UnsupportedOSPlatform("windows")]
    internal static void MakeDirectoriesRemovable(string root)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.TryPop(out var dir))
        {
            if (Attributes(dir) is not { } a || a.HasFlag(FileAttributes.ReparsePoint)) continue;
            File.SetUnixFileMode(dir, File.GetUnixFileMode(dir) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var child in Directory.EnumerateDirectories(dir)) directories.Push(child);
        }
    }

    // Apply directory permissions last, children first: an upstream directory can be read-only.
    internal static void ApplyDirectoryModes(Dictionary<string, UnixFileMode> modes)
    {
        if (!OperatingSystem.IsWindows())
            foreach (var (dir, mode) in modes.OrderByDescending(item => item.Key.Length))
                File.SetUnixFileMode(dir, mode);
    }

    // Keep rwx bits, never apply archive-supplied setuid/setgid/sticky bits.
    internal const UnixFileMode Permissions = (UnixFileMode)0x1ff;

    internal static string AppImageFileName(string? name)
    {
        if (name == null || name.StartsWith('.') || !name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A portable AppImage needs a non-hidden .AppImage filename as its launch path.");
        return Component(name); // No path separators, device names, or reserved installer names.
    }

    internal static async Task WriteAppImageAsync(Stream input, string stage, string name, CancellationToken token)
    {
        // AppImage puts its type marker in the ELF identification bytes. Check the prefix
        // before copying the rest; neither seek nor execute the downloaded file.
        var ident = new byte[16];
        if (await input.ReadAtLeastAsync(ident, ident.Length, throwOnEndOfStream: false, token) != ident.Length ||
            !ident.AsSpan(0, 4).SequenceEqual("\u007fELF"u8) ||
            !ident.AsSpan(8, 2).SequenceEqual("AI"u8) || ident[10] is not (1 or 2))
            throw new InvalidDataException("The download is not a recognized AppImage (expected an ELF header with an AppImage type 1 or 2 marker).");

        var path = Path.Combine(stage, name);
        RejectLinks(path);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(ident, token);
        await input.CopyToAsync(file, token);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
    }

    internal static async Task ExtractZipAsync(Stream input, string work, string stage, bool portable, CancellationToken token)
    {
        // ZipArchive otherwise buffers a non-seekable HTTP response entirely in memory.
        await using var spool = !input.CanSeek
            ? new FileStream(Path.Combine(work, "package.zip"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
            : null;
        if (spool != null)
        {
            await input.CopyToAsync(spool, token);
            spool.Position = 0;
        }

        using var archive = new ZipArchive(spool ?? input, ZipArchiveMode.Read, leaveOpen: true);
        var directoryModes = new Dictionary<string, UnixFileMode>();
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            int kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if (kind is not (0 or 0x4000 or 0x8000) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Unsupported zip entry type: '{entry.FullName}'.");

            var name = entry.FullName.Replace('\\', '/');
            bool trailingSlash = name.EndsWith('/');
            string path = Path.Combine(stage, RelativePath(trailingSlash ? name[..^1] : name));
            RejectLinks(path);
            var mode = (UnixFileMode)(entry.ExternalAttributes >> 16) & Permissions;
            bool preserveMode = portable && (kind != 0 || mode != 0);
            if (trailingSlash || kind == 0x4000 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0)
            {
                if (entry.Length != 0) throw new InvalidDataException($"Directory entry contains data: '{name}'.");
                Directory.CreateDirectory(path);
                if (preserveMode) directoryModes[path] = mode;
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open();
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(file, token);
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(path, preserveMode ? mode : File.GetUnixFileMode(path) | (mode & execute));
            }
        }
        ApplyDirectoryModes(directoryModes);
    }
}
