using System.Text.Json;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class CatalogSettingsTests
{
    public static Task RunAsync()
    {
        string directory = Directory.CreateTempSubdirectory("SimpleAppHub-settings-").FullName;
        try
        {
            string file = Path.Combine(directory, "settings.json");
            string remote = "https://raw.githubusercontent.com/zezba9000/SimpleAppHub.Catalogs/main/catalog.json";
            string custom = "https://example.invalid/apps.json";
            string local = Path.Combine(directory, "local.json");
            string localUri = new Uri(local).AbsoluteUri;
            string[] roots = [Path.Combine(directory, "first"), Path.Combine(directory, "second")];

            var fresh = HubSettings.Load(file);
            if (OperatingSystem.IsLinux())
            {
                string homeRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SimpleAppHub");
                Check(Path.IsPathFullyQualified(homeRoot) && fresh.ActiveRoot == homeRoot &&
                    HubSettings.Load(file).Roots.SequenceEqual([homeRoot]), "New Linux installs must default to ~/SimpleAppHub.");
            }
            else if (OperatingSystem.IsMacOS())
            {
                const string applicationsRoot = "/Applications/SimpleAppHub";
                Check(fresh.ActiveRoot == applicationsRoot && HubSettings.Load(file).Roots.SequenceEqual([applicationsRoot]),
                    "New macOS installs must default to /Applications/SimpleAppHub.");
            }
            Check(fresh.DefaultCatalogSeeded && fresh.Catalogs.SequenceEqual([remote]), "First run did not seed the remote.");
            Check(File.Exists(file) && HubSettings.Load(file).Catalogs.SequenceEqual([remote]), "Seed was not persisted.");

            void Upgrade(object legacy, params string[] expected)
            {
                File.WriteAllText(file, JsonSerializer.Serialize(legacy));
                var upgraded = HubSettings.Load(file);
                Check(upgraded.Roots.SequenceEqual(roots) && upgraded.ActiveRoot == roots[1], "Upgrade lost installation preferences.");
                Check(upgraded.Catalogs.SequenceEqual(expected), "Wrong feed order or duplicate after upgrade.");
                using var saved = JsonDocument.Parse(File.ReadAllText(file));
                Check(saved.RootElement.GetProperty("DefaultCatalogSeeded").GetBoolean(), "Upgrade was only applied in memory.");
            }

            Upgrade(new { Catalog = "", Roots = roots, ActiveRoot = roots[1] }, remote);
            Upgrade(new { Catalog = local, Roots = roots, ActiveRoot = roots[1] }, localUri, remote);
            Upgrade(new { Catalogs = Array.Empty<string>(), Roots = roots, ActiveRoot = roots[1] }, remote);
            Upgrade(new { Catalogs = new[] { custom, local }, Roots = roots, ActiveRoot = roots[1] }, custom, localUri, remote);
            Upgrade(new { Catalogs = new[] { custom, remote + "#fragment", local, remote, HubSettings.SampleCatalog.LocalPath, localUri },
                Roots = roots, ActiveRoot = roots[1] }, custom, remote, localUri);

            foreach (string[] preferences in new string[][] { [localUri, custom], [] })
            {
                var edited = HubSettings.Load(file) with { Catalogs = preferences, ActiveRoot = roots[0] };
                edited.Save(file);
                var reopened = HubSettings.Load(file);
                Check(reopened.Catalogs.SequenceEqual(preferences), "Restart re-added a removed feed or reordered preferences.");
                Check(reopened.ActiveRoot == roots[0] && reopened.Roots.SequenceEqual(roots), "Restart lost saved installation preferences.");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
        return Task.CompletedTask;
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
