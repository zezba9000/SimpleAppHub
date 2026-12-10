using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class PluginStoreTests
{
    public static Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("Hub-PluginStore-");
        try
        {
            string root = Path.Combine(temp.FullName, "plugins");
            string first = Package("Fixture.A", typeof(PluginFixtureA));
            string second = Package("fixture.b", typeof(PluginFixtureB));
            using (var store = new PluginStore(root))
            {
                IPlugin a;
                var attributes = File.GetAttributes(first);
                File.SetAttributes(first, attributes | FileAttributes.ReadOnly);
                try { a = store.Install(first).Instance!; }
                finally { File.SetAttributes(first, attributes); }
                var b = store.Install(second).Instance!;
                var depA = PrivateDependency(a);
                var depB = PrivateDependency(b);
                Check(depA != depB && depA != typeof(CodeReposSource).Assembly && depB != typeof(CodeReposSource).Assembly,
                    "Plugins must each bind their own copy of an ordinary managed dependency.");
                Check(a is not PluginFixtureA && a is IDisposable, "Wrong load context or unshared contract identity.");
                Check(ReferenceEquals(store.Load().First().Instance, a), "Listing activated a plugin twice.");
                Throws<IOException>(() => store.Install(Package("FIXTURE.A", typeof(PluginFixtureB))));
                foreach (var id in new[] { "blender", "CodeRepos", "KriTa", "../bad" })
                    Throws<InvalidDataException>(() => store.Install(Package(id, typeof(PluginFixtureA))));
                Throws<InvalidDataException>(() => store.Install(Package("wrong.id", typeof(PluginFixtureA))));
                Throws<InvalidDataException>(() => store.Install(Package("wrong.type", typeof(string))));
                Throws<InvalidDataException>(() => store.Install(Package("wrong.ctor", typeof(NoPluginConstructor))));
                Throws<JsonException>(() => store.Install(Package("malformed", typeof(PluginFixtureA), manifest: "{")));
                Throws<InvalidDataException>(() => store.Install(Package("missing", typeof(PluginFixtureA), manifest: "{}")));
                Throws<InvalidDataException>(() => store.Install(Package("traversal", typeof(PluginFixtureA),
                    zip => zip.CreateEntry("../not-a-package-file"))));
                Throws<InvalidDataException>(() => store.Install(Package("link", typeof(PluginFixtureA),
                    zip => zip.CreateEntry("link").ExternalAttributes = unchecked((int)0xa0000000))));
                Check(store.Load().Count == 2, "A rejected install left a registration.");

                var unmanaged = Directory.CreateDirectory(Path.Combine(root, "unmanaged")).FullName;
                File.WriteAllText(Path.Combine(unmanaged, "package.zip"), "not ours");
                Throws<IOException>(() => store.Install(Package("unmanaged", typeof(PluginFixtureA))));
                Throws<InvalidOperationException>(() => store.Remove("unmanaged"));
                Check(File.ReadAllText(Path.Combine(unmanaged, "package.zip")) == "not ours", "Unowned destination changed.");
            }

            File.Delete(first);
            File.Delete(second);
            using (var reopened = new PluginStore(root))
            {
                var plugins = reopened.Load();
                Check(plugins.Count == 2 && plugins.All(p => p.Instance != null && p.Error == null), "Restart lost installed plugins.");
                Check(plugins[0].Name == "Test Fixture.A" && PrivateDependency(plugins[0].Instance!) != null, "Restart lost metadata or dependency.");
                reopened.Remove("FIXTURE.A");
                Check(plugins[0].Instance!.Name == "disposed" && reopened.Load().Single().Id == "fixture.b", "Removal didn't release the right instance.");
                reopened.Install(Package("Fixture.A", typeof(PluginFixtureA)));
            }
            // A damaged owned package must not prevent startup or loading other installed plugins.
            string broken = Path.Combine(root, "fixture.a", "package.zip");
            File.WriteAllText(broken, "not a ZIP");
            using (var reopened = new PluginStore(root))
            {
                var plugins = reopened.Load();
                Check(plugins[0] is { Instance: null, Error.Length: > 0 } && plugins[1].Instance != null, "Damaged plugin wasn't isolated.");
                using var locked = File.Open(broken, FileMode.Open, FileAccess.Read, FileShare.Read);
                reopened.Remove("fixture.a"); // Windows: ZIP deletion will be retried on next startup.
                Check(reopened.Load().Single().Id == "fixture.b", "Deferred removal left plugin active.");
            }
            using (var reopened = new PluginStore(root))
            {
                Check(reopened.Load().Single().Id == "fixture.b" && !File.Exists(broken), "Removed plugin reappeared or wasn't cleaned up.");
                var foreign = Path.Combine(root, "fixture.b", "unrelated.txt");
                File.WriteAllText(foreign, "keep");
                reopened.Remove("fixture.b");
                Check(File.ReadAllText(foreign) == "keep" && reopened.Load().Count == 0, "Removal deleted unrelated files.");
            }

            string Package(string id, Type type, Action<ZipArchive>? extra = null, string? manifest = null)
            {
                string path = Path.Combine(temp.FullName, Guid.NewGuid() + ".zip");
                using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                var entry = "lib/" + Path.GetFileName(typeof(PluginFixtureA).Assembly.Location);
                manifest ??= JsonSerializer.Serialize(new { id, name = "Test " + id, assembly = entry, type = type.FullName });
                using (var text = zip.CreateEntry("plugin.json").Open()) text.Write(Encoding.UTF8.GetBytes(manifest));
                foreach (var assembly in new[] { typeof(PluginFixtureA).Assembly, typeof(IPlugin).Assembly, typeof(CodeReposSource).Assembly })
                    zip.CreateEntryFromFile(assembly.Location, "lib/" + Path.GetFileName(assembly.Location));
                extra?.Invoke(zip);
                return path;
            }
        }
        finally { temp.Delete(true); }
        return Task.CompletedTask;
    }

    private static Assembly PrivateDependency(IPlugin instance)
    {
        var context = AssemblyLoadContext.GetLoadContext(instance.GetType().Assembly)!;
        Check(context.IsCollectible && context != AssemblyLoadContext.Default, "Plugin was not isolated.");
        Check(instance.Name == typeof(CodeReposSource).Assembly.FullName, "Private dependency did not resolve.");
        Check(!context.Assemblies.Any(a => a.GetName().Name == typeof(IPlugin).Assembly.GetName().Name),
            "The package's copy of the shared contract was loaded.");
        return context.Assemblies.Single(a => a.GetName().Name == typeof(CodeReposSource).Assembly.GetName().Name);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }
}

// The tests assembly doubles as two external plugin entry points. Only the contract is shared with the host;
// CodeRepos is an ordinary packaged dependency here, deliberately also available in the default context.
public class PluginFixtureA : IPlugin, IDisposable
{
    private bool _disposed;
    public virtual string Id => "Fixture.A";
    public string Name => _disposed ? "disposed" : typeof(CodeReposSource).Assembly.FullName!;
    public void Dispose() => _disposed = true;
}

public sealed class PluginFixtureB : PluginFixtureA
{
    public override string Id => "fixture.b";
}

public sealed class NoPluginConstructor(string id) : PluginFixtureA
{
    public override string Id => id;
}
