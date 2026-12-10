using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using static SimpleAppHub.Services.InstallerFiles;

namespace SimpleAppHub.Services;

internal static class TarXzArchive
{
    internal static async Task ExtractAsync(Stream input, string work, string stage, CancellationToken token)
    {
        // Spool only the compressed download. xz receives a fixed local filename, not
        // a catalog URL or archive entry, and the uncompressed tar streams into .NET.
        const string archive = "package.tar.xz";
        await using (var spool = new FileStream(Path.Combine(work, archive), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await input.CopyToAsync(spool, token);

        var start = new ProcessStartInfo
        {
            FileName = "xz",
            ArgumentList = { "--format=xz", "--decompress", "--stdout", "--", archive },
            WorkingDirectory = work,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment.Remove("XZ_DEFAULTS");
        start.Environment.Remove("XZ_OPT");
        using var xz = new Process { StartInfo = start };
        token.ThrowIfCancellationRequested();
        try { xz.Start(); }
        catch (Win32Exception ex)
        {
            throw new IOException("Cannot start the xz decompressor. Install XZ Utils to install .tar.xz packages.", ex);
        }

        var error = xz.StandardError.ReadToEndAsync();
        // Interrupt a pipe read even when the platform cannot cancel the pending read.
        using var onCancel = token.Register(Stop);
        try
        {
            var tar = xz.StandardOutput.BaseStream;
            await ExtractTarAsync(tar, stage, token);
            // TarReader stops at the end marker. Drain remaining padding and wait for
            // xz to verify its checksum before the installer commits anything.
            await tar.CopyToAsync(Stream.Null, token);
            await xz.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            if (xz.ExitCode != 0)
                throw new InvalidDataException($"xz could not decompress the package: {(await error).Trim()}");
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is IOException or InvalidDataException)
        {
            throw new OperationCanceledException("Package extraction was canceled.", ex, token);
        }
        finally
        {
            Stop();
            await xz.WaitForExitAsync();
            await error;
        }

        void Stop()
        {
            if (xz.HasExited) return;
            try { xz.Kill(); }
            catch (InvalidOperationException) when (xz.HasExited) { }
        }
    }

    internal static async Task ExtractTarAsync(Stream tar, string stage, CancellationToken token)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var links = new Dictionary<string, (string Target, bool Hard)>(comparer);
        var directoryModes = new Dictionary<string, UnixFileMode>(comparer);
        using var reader = new TarReader(tar, leaveOpen: true);
        while (await reader.GetNextEntryAsync(copyData: false, token) is { } entry)
        {
            token.ThrowIfCancellationRequested();
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes) continue;
            var name = entry.Name.Replace('\\', '/');
            if (entry.EntryType == TarEntryType.Directory && name is "." or "./") continue; // Never chmod the stage.
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            if (entry.EntryType == TarEntryType.Directory && name.EndsWith('/')) name = name[..^1];
            var path = Path.Combine(stage, RelativePath(name));
            RejectLinks(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(path);
                    directoryModes[path] = entry.Mode & Permissions;
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                case TarEntryType.ContiguousFile:
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        if (entry.DataStream != null) await entry.DataStream.CopyToAsync(output, token);
                        if (output.Length != entry.Length) throw new InvalidDataException($"Truncated tar file '{name}'.");
                    }
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, entry.Mode & Permissions);
                    break;
                case TarEntryType.SymbolicLink:
                case TarEntryType.HardLink:
                    // Symbolic target names are relative to the link's directory; hard
                    // link names are relative to the archive root and may appear later.
                    bool hard = entry.EntryType == TarEntryType.HardLink;
                    if (!links.TryAdd(path, (entry.LinkName.Replace('\\', '/'), hard)))
                        throw new InvalidDataException($"Duplicate tar link '{name}'.");
                    break;
                default:
                    throw new InvalidDataException($"Unsupported tar entry type {entry.EntryType} for '{name}'.");
            }
        }

        // No archive link exists while processing ordinary entries. An entry below a
        // proposed link would have created a directory at that path; refuse the conflict.
        foreach (var path in links.Keys)
            if (Attributes(path) != null) throw new InvalidDataException($"Conflicting tar link '{path}'.");
        foreach (var (path, link) in links)
        {
            token.ThrowIfCancellationRequested();
            int hops = 0;
            var source = ResolveTarget(path, ref hops);
            RejectLinks(source);
            if (File.Exists(source))
            {
                // Materialize a plain file. The launch file may itself be such an alias,
                // and discovery deliberately rejects symlinks in the launch path.
                await using var input = File.OpenRead(source);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, token);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, File.GetUnixFileMode(source));
            }
            else if (!link.Hard && Directory.Exists(source))
            {
                // Directory aliases should not duplicate whole trees. Rebase against
                // the validated physical directory so the link survives the stage move.
                var relative = Path.GetRelativePath(Path.GetDirectoryName(path)!, source);
                if (relative.Split(Path.DirectorySeparatorChar).All(part => part is "." or ".."))
                    throw new InvalidDataException($"Tar directory link points to an ancestor: '{path}'.");
                Directory.CreateSymbolicLink(path, relative);
            }
            else throw new InvalidDataException($"Missing or invalid target for tar link '{path}'.");
        }
        ApplyDirectoryModes(directoryModes);

        string ResolveTarget(string path, ref int hops)
        {
            // Walk the archive's declared links rather than following filesystem links.
            // Resolve each prefix before processing "..", just as POSIX path lookup does.
            if (++hops > 40) throw new InvalidDataException("Cyclic or excessively deep tar link chain.");
            var (name, hard) = links[path];
            if (name.Length == 0 || name.StartsWith('/')) throw new InvalidDataException($"Invalid tar link target: '{name}'.");
            string current = hard ? stage : Path.GetDirectoryName(path)!;
            foreach (var part in name.Split('/'))
            {
                if (!Directory.Exists(current)) throw new InvalidDataException($"Invalid directory in tar link target: '{name}'.");
                if (part is "." or "") continue;
                if (part == "..")
                {
                    if (comparer.Equals(current, stage)) throw new InvalidDataException($"Tar link escapes the package: '{name}'.");
                    current = Path.GetDirectoryName(current)!;
                }
                else
                {
                    current = Path.Combine(current, Component(part));
                    if (links.ContainsKey(current)) current = ResolveTarget(current, ref hops);
                }
            }
            return current;
        }
    }
}
