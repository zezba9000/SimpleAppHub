using System.Security.Cryptography;
using System.Text;
using SimpleAppHub.Plugin;
using static SimpleAppHub.Services.InstallerFiles;

namespace SimpleAppHub.Services;

internal sealed partial class AppMenuShortcuts
{
    private readonly string? directory;

    internal static AppMenuShortcuts ForCurrentUser()
    {
        string? path = null;
        if (OperatingSystem.IsWindows())
            path = Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.DoNotVerify);
        else if (OperatingSystem.IsLinux())
        {
            string? data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!Path.IsPathFullyQualified(data ?? ""))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                data = Path.IsPathFullyQualified(home) ? Path.Combine(home, ".local", "share") : null;
            }
            if (data != null) path = Path.Combine(data, "applications");
        }
        return new(string.IsNullOrEmpty(path) ? null : path);
    }

    internal AppMenuShortcuts(string? applicationsDirectory)
    {
        if (applicationsDirectory == null || (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())) return;
        var menu = HubSettings.NormalizeRoot(applicationsDirectory);
        directory = OperatingSystem.IsWindows() ? Path.Combine(menu, "SimpleAppHub") : menu;
    }

    internal bool Enabled => directory != null;

    private sealed record Entry(string Slot, string Id, string Name, string Path, string? LegacyPath = null);

    private Entry Locate(InstalledApp app)
    {
        // Never take a shortcut name, menu path or working directory from the marker's launch field.
        var slot = Path.Combine(HubSettings.NormalizeRoot(app.Root), Component(app.Name), Component(app.FolderName));
        var identity = OperatingSystem.IsWindows() ? ComparablePath(slot).ToUpperInvariant() : slot;
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var label = app.IsLatest ? app.FolderName : "version " + app.FolderName;
        var name = $"{app.Name} ({label})";
        if (!OperatingSystem.IsWindows())
            return new(slot, id, name, Path.Combine(directory!, $"simpleapphub-{id}.desktop"));

        var stem = $"{Shorten(app.Name)} ({Shorten(app.FolderName)})";
        var legacy = Path.Combine(directory!, $"{Shorten(app.Name)} ({Shorten(label)}) [{id[..16]}].lnk");
        return new(slot, id, name, Path.Combine(directory!, stem + ".lnk"), legacy);
    }

    // Reuse a numbered copy even if an earlier install has since been removed.
    private Entry ResolveCollision(Entry entry)
    {
        if (entry.LegacyPath == null || !Directory.Exists(directory)) return entry;
        if (IsOwned(entry)) return entry;
        var stem = Path.GetFileNameWithoutExtension(entry.Path);
        foreach (var path in Directory.EnumerateFiles(directory, stem + " (*).lnk"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length <= stem.Length + 3 || !int.TryParse(name.AsSpan()[(stem.Length + 2)..^1], out int n) ||
                n < 2 || !name.Equals($"{stem} ({n})", StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = entry with { Path = path };
            if (IsOwned(candidate)) return candidate;
        }
        var available = entry;
        for (int n = 2; Attributes(available.Path).HasValue; n++)
            available = entry with { Path = Path.Combine(directory, $"{stem} ({n}).lnk") };
        return available;
    }

    private static bool IsOwned(Entry entry) =>
        Attributes(entry.Path) is { } attributes && Owns(entry, attributes);

    internal void MigrateWindowsLink(InstalledApp app)
    {
        if (directory == null || !OperatingSystem.IsWindows() || IsLinkedWindowsGroup()) return;
        var entry = Locate(app);
        var old = entry with { Path = entry.LegacyPath! };
        if (!IsOwned(old)) return;
        entry = ResolveCollision(entry);
        if (IsOwned(entry)) File.Delete(old.Path);
        else File.Move(old.Path, entry.Path);
    }

    private static string Shorten(string text)
    {
        const int limit = 80;
        if (text.Length <= limit) return text;
        return text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";
    }

    // Compare the DOS/UNC and extended-length spellings of a Windows path as
    // one slot, without rewriting the actual filesystem paths used to create the link.
    private static string ComparablePath(string path)
    {
        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
            if (path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\') return path[4..];
        }
        return path;
    }

    internal void Write(InstalledApp app, string absoluteLaunchFile)
    {
        if (directory == null) return;
        var entry = Locate(app);
        if (!Path.IsPathFullyQualified(absoluteLaunchFile))
            throw new InvalidDataException("A menu shortcut needs an absolute launch file.");
        string launch = Path.GetFullPath(absoluteLaunchFile);
        var relative = Path.GetRelativePath(ComparablePath(entry.Slot), ComparablePath(launch));
        if (Path.IsPathRooted(relative) || relative == "." || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("The menu launch file must be inside the installed slot.");
        RejectLinks(launch);
        if (!File.Exists(launch)) throw new FileNotFoundException("Menu launch file not found.", launch);

        if (IsLinkedWindowsGroup()) throw new IOException($"The menu folder '{directory}' is a link.");
        Directory.CreateDirectory(directory);
        entry = ResolveCollision(entry);
        var temp = Path.Combine(directory, ".simpleapphub-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            if (OperatingSystem.IsWindows()) WriteShellLink(temp, entry.Slot, launch, entry.Id);
            else if (OperatingSystem.IsLinux())
                File.WriteAllText(temp, DesktopEntry(entry.Name, entry.Slot, launch, CanExecute(launch), entry.Id));

            var attributes = Attributes(entry.Path);
            if (attributes.HasValue && !Owns(entry, attributes.Value))
                throw new IOException($"Menu entry '{entry.Path}' is not owned by this installation.");
            // Same-directory rename: a failed write preserves the previous entry. When
            // creating an entry, don't clobber a file that arrived after the check.
            File.Move(temp, entry.Path, overwrite: attributes.HasValue);
            if (entry.LegacyPath is { } legacy && IsOwned(entry with { Path = legacy })) File.Delete(legacy);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    internal void Remove(InstalledApp app)
    {
        if (directory == null || IsLinkedWindowsGroup()) return;
        var entry = ResolveCollision(Locate(app));
        if (IsOwned(entry)) File.Delete(entry.Path);
        if (entry.LegacyPath is { } legacy && IsOwned(entry with { Path = legacy })) File.Delete(legacy);
        if (OperatingSystem.IsWindows())
        {
            // Never recurse: someone else's shortcut may share our menu folder.
            try { Directory.Delete(directory); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private bool IsLinkedWindowsGroup() => OperatingSystem.IsWindows() &&
        Attributes(directory!) is { } attributes && attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool Owns(Entry entry, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
        return OperatingSystem.IsWindows() ? OwnsShellLink(entry.Path, entry.Id) : OwnsDesktopEntry(entry.Path, entry.Id);
    }
}
