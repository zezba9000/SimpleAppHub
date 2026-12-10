using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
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

    internal static string ReadLaunch(string dir)
    {
        string manifest = Path.Combine(dir, "metadata.xml");
        RejectLinks(manifest);
        using var file = File.OpenRead(manifest);
        using var reader = XmlReader.Create(file, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 1024 * 1024
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != "metadata" || root.Elements("launch").ToArray() is not [var launch] || launch.HasElements)
            throw new InvalidDataException("metadata.xml must contain one <metadata><launch> path.");
        return RelativePath(launch.Value.Trim());
    }

    internal static async Task ExtractAsync(Stream input, string work, string stage, CancellationToken token)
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
            if (trailingSlash || kind == 0x4000 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0)
            {
                if (entry.Length != 0) throw new InvalidDataException($"Directory entry contains data: '{name}'.");
                Directory.CreateDirectory(path);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open();
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(file, token);
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(path, File.GetUnixFileMode(path) | ((UnixFileMode)(entry.ExternalAttributes >> 16) & execute));
            }
        }
    }
}
