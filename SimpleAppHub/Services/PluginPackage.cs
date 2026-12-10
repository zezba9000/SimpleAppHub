using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Services;

/// <summary>Local managed plugins are trusted code. Their ZIP is never extracted into the hub or the filesystem.</summary>
internal sealed class PluginPackage
{
    private readonly Dictionary<string, byte[]> _assemblies = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _entry;
    private readonly string _type;
    internal string Id { get; }
    internal string Name { get; }

    internal PluginPackage(string path)
    {
        InstallerFiles.RejectLinks(path);
        using var zip = ZipFile.OpenRead(path);
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
        {
            var name = e.FullName.Replace('\\', '/');
            var kind = (e.ExternalAttributes >> 16) & 0xf000;
            if (kind is not (0 or 0x4000 or 0x8000) || (e.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Unsupported plugin ZIP entry: '{name}'.");
            var directory = name.EndsWith('/') || kind == 0x4000 || (e.ExternalAttributes & (int)FileAttributes.Directory) != 0;
            var relative = InstallerFiles.RelativePath(name.EndsWith('/') ? name[..^1] : name);
            if (directory)
            {
                if (e.Length != 0) throw new InvalidDataException($"Directory entry contains data: '{name}'.");
            }
            else if (!files.TryAdd(relative, e))
                throw new InvalidDataException($"Duplicate plugin ZIP entry: '{name}'.");
        }

        if (!files.TryGetValue("plugin.json", out var manifest))
            throw new InvalidDataException("The ZIP must contain plugin.json at its root.");
        using var stream = manifest.Open();
        using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
        string Field(string key) =>
            json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()! : throw new InvalidDataException($"plugin.json requires a non-empty '{key}' string.");
        Id = ValidateId(Field("id"));
        Name = Field("name");
        _entry = InstallerFiles.RelativePath(Field("assembly"));
        _type = Field("type");
        if (!_entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !files.ContainsKey(_entry))
            throw new InvalidDataException($"Plugin assembly '{_entry}' is not a DLL in this package.");

        // Keep private managed assemblies alive for lazy resolution without pinning a single file on disk.
        foreach (var (relative, file) in files)
        {
            if (!relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            using var input = file.Open();
            var image = GC.AllocateUninitializedArray<byte>(checked((int)file.Length));
            input.ReadExactly(image);
            _assemblies.Add(relative, image);
        }
    }

    internal static string ValidateId(string id)
    {
        InstallerFiles.Component(id);
        if (id.StartsWith('.') || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new InvalidDataException($"Invalid plugin ID '{id}'; use letters, digits, dots, hyphens or underscores.");
        if (id.Equals("coderepos", StringComparison.OrdinalIgnoreCase) || id.Equals("blender", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{id}' is a built-in plugin ID.");
        return id;
    }

    // The entry type is supplied by a ZIP after publish; the host linker cannot analyze it.
    // Never use reflection to discover types in the trimmed host or its contract assembly.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The loaded assemblies come from an external plugin package.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The entry type is in an external, untrimmed plugin assembly.")]
    internal (IPlugin Instance, AssemblyLoadContext Context) Activate()
    {
        var context = new PackageContext(Id, Path.GetDirectoryName(_entry)!, _assemblies);
        IPlugin? plugin = null;
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(_assemblies[_entry], writable: false));
            var type = assembly.GetType(_type) ?? throw new InvalidDataException($"Plugin entry type '{_type}' was not found in '{_entry}'.");
            if (type.Assembly != assembly || !type.IsClass || !type.IsVisible || type.IsAbstract || type.ContainsGenericParameters ||
                !typeof(IPlugin).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is not { } constructor)
                throw new InvalidDataException($"'{_type}' must be a public, concrete IPlugin with a public parameterless constructor.");
            try { plugin = (IPlugin)constructor.Invoke(null); }
            catch (TargetInvocationException ex)
            {
                throw new InvalidDataException($"Could not start plugin '{Id}': {ex.GetBaseException().Message}", ex);
            }
            if (!string.Equals(plugin.Id, Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The entry type's plugin ID must match manifest ID '{Id}'.");
            return (plugin, context);
        }
        catch
        {
            Release(plugin, context);
            throw;
        }
    }

    internal static void Release(IPlugin? plugin, AssemblyLoadContext? context)
    {
        try { (plugin as IDisposable)?.Dispose(); }
        catch (Exception ex) { Trace.TraceWarning($"Could not dispose '{context?.Name}': {ex.Message}"); }
        // A plugin can also register its own Unloading handlers; don't let a failure stop the store.
        try { context?.Unload(); }
        catch (Exception ex) { Trace.TraceWarning($"Could not unload '{context?.Name}': {ex.Message}"); }
    }

    private sealed class PackageContext(string id, string directory, Dictionary<string, byte[]> images)
        : AssemblyLoadContext($"SimpleAppHub plugin: {id}", isCollectible: true)
    {
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Private dependencies are loaded from external plugin bytes.")]
        protected override Assembly? Load(AssemblyName name)
        {
            var contract = typeof(IPlugin).Assembly;
            if (string.Equals(name.Name, contract.GetName().Name, StringComparison.OrdinalIgnoreCase)) return contract;
            // A settings control is hosted in the main Avalonia visual tree: it must
            // share the host's UI types, even when a package also contains those DLLs.
            if (name.Name?.StartsWith("Avalonia.", StringComparison.Ordinal) == true &&
                Default.Assemblies.FirstOrDefault(a => a.GetName().Name == name.Name) is { } sharedUi)
                return sharedUi;
            var relative = Path.Combine(name.CultureName ?? "", name.Name + ".dll");
            if (images.TryGetValue(Path.Combine(directory, relative), out var image) || images.TryGetValue(relative, out image))
                return LoadFromStream(new MemoryStream(image, writable: false));
            return null; // Framework assemblies are supplied by the normal runtime binder.
        }
    }
}
