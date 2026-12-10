using System.Diagnostics;
using System.Runtime.Loader;
using SimpleAppHub.Plugin;
using static SimpleAppHub.Services.InstallerFiles;

namespace SimpleAppHub.Services;

internal sealed record InstalledPlugin(string Id, string Name, IPlugin? Instance, string? Error);

/// <summary>Owns registrations and package bytes only. User preferences live outside this store.</summary>
internal sealed class PluginStore(string root) : IDisposable
{
    private const string Active = ".simpleapphub-plugin";
    private const string Removed = ".simpleapphub-removed";
    private const string Stage = ".simpleapphub-stage-";
    private const string Payload = "package.zip";
    private const string Signature = "SimpleAppHub.PluginStore/1:";
    private readonly string _root = Path.GetFullPath(root);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _disposed;

    private sealed record Entry(Guid Owner, InstalledPlugin Plugin, AssemblyLoadContext? Context)
    {
        internal void Release() => PluginPackage.Release(Plugin.Instance, Context);
    }

    public IReadOnlyList<InstalledPlugin> Load()
    {
        lock (_gate)
        {
            using var lease = LockStore();
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Directory.GetDirectories(_root))
            {
                var id = Path.GetFileName(dir);
                try
                {
                    if (id.StartsWith(Stage, StringComparison.Ordinal))
                    {
                        if (Guid.TryParseExact(id[Stage.Length..], "N", out var staged)) Clean(dir, Active, staged);
                        continue;
                    }
                    PluginPackage.ValidateId(id);
                    if (id != id.ToLowerInvariant()) continue; // One canonical registration path on every OS.
                    if (ReadOwner(dir, Removed) is { } retired) { Clean(dir, Removed, retired); continue; }
                    if (ReadOwner(dir, Active) is not { } owner) continue;
                    found.Add(id);
                    if (_entries.TryGetValue(id, out var cached) && cached.Owner == owner) continue;
                    Forget(id);

                    string name = id;
                    try
                    {
                        var package = new PluginPackage(Path.Combine(dir, Payload));
                        if (!package.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Installed plugin ID differs from its registration.");
                        name = package.Name;
                        _entries[id] = Activate(package, owner);
                    }
                    catch (Exception ex)
                    {
                        // The receipt is independent of the ZIP, so even unreadable packages remain removable.
                        _entries[id] = new(owner, new(id, name, null, ex.GetBaseException().Message), null);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Trace.TraceWarning($"Skipping plugin store directory '{dir}': {ex.Message}");
                }
            }
            foreach (var id in _entries.Keys.Where(id => !found.Contains(id)).ToArray()) Forget(id);
            return _entries.Values.Select(e => e.Plugin).OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public InstalledPlugin Install(string zipPath)
    {
        lock (_gate)
        {
            using var lease = LockStore();
            var owner = Guid.NewGuid();
            var stage = Path.Combine(_root, Stage + owner.ToString("N"));
            if (Attributes(stage) != null) throw new IOException("Plugin staging path already exists.");
            Directory.CreateDirectory(stage);
            Entry? loaded = null;
            try
            {
                File.WriteAllText(Path.Combine(stage, Active), Signature + owner.ToString("N"));
                var zip = Path.Combine(stage, Payload);
                // Copy bytes, not source file attributes (a read-only ZIP must remain removable).
                using (var input = File.OpenRead(zipPath))
                using (var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                var package = new PluginPackage(zip);
                var destination = DirectoryFor(package.Id);
                if (ReadOwner(destination, Removed) is { } retired) Clean(destination, Removed, retired);
                if (Attributes(destination) != null)
                    throw new IOException($"Plugin '{package.Id}' already exists or its destination is occupied.");
                loaded = Activate(package, owner);
                Directory.Move(stage, destination); // Commit both the checked package and its receipt; never overwrite.
                Forget(package.Id);
                _entries[package.Id] = loaded;
                var result = loaded.Plugin;
                loaded = null;
                return result;
            }
            finally
            {
                loaded?.Release();
                Clean(stage, Active, owner);
            }
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            using var lease = LockStore();
            var dir = DirectoryFor(PluginPackage.ValidateId(id));
            if (ReadOwner(dir, Active) is not { } owner) throw new InvalidOperationException($"'{id}' is not an installed plugin.");
            if (_entries.TryGetValue(id, out var entry) && entry.Owner != owner)
                throw new IOException($"Plugin '{id}' has changed; reload before removing it.");
            // Renaming only the receipt commits deactivation even if an external program has locked the ZIP.
            File.Move(Path.Combine(dir, Active), Path.Combine(dir, Removed));
            Forget(id);
            Clean(dir, Removed, owner);
        }
    }

    private static Entry Activate(PluginPackage package, Guid owner)
    {
        var (plugin, context) = package.Activate();
        return new(owner, new(package.Id, package.Name, plugin, null), context);
    }

    private FileStream LockStore()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var path = Path.Combine(_root, ".simpleapphub-store.lock");
        RejectLinks(path);
        Directory.CreateDirectory(_root);
        // Covers other hub processes as well: startup cleanup cannot collect another install's staging directory.
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private string DirectoryFor(string id) => Path.Combine(_root, id.ToLowerInvariant());

    private static Guid? ReadOwner(string dir, string marker)
    {
        var path = Path.Combine(dir, marker);
        RejectLinks(path);
        if (!File.Exists(path) || new FileInfo(path).Length != Signature.Length + 32) return null;
        var text = File.ReadAllText(path);
        return text.StartsWith(Signature, StringComparison.Ordinal) && Guid.TryParseExact(text[Signature.Length..], "N", out var id)
            ? id : null;
    }

    private static void Clean(string dir, string marker, Guid owner)
    {
        try
        {
            if (ReadOwner(dir, marker) != owner) return;
            var zip = Path.Combine(dir, Payload);
            if (Attributes(zip) is { } attrs && (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                File.Delete(zip);
            File.Delete(Path.Combine(dir, marker));
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Plugin store cleanup deferred for '{dir}': {ex.Message}");
        }
    }

    private void Forget(string id)
    {
        if (_entries.Remove(id, out var old)) old.Release();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var entry in _entries.Values) entry.Release();
            _entries.Clear();
        }
    }
}
