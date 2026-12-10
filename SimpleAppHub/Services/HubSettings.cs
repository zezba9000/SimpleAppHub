using System.Text.Json;

namespace SimpleAppHub.Services;

// Catalogs is the editable list. Only the bundled sample lives outside settings.
internal sealed record HubSettings(string[] Catalogs, string[] Roots, string ActiveRoot, bool DefaultCatalogSeeded)
{
    public bool BlenderEnabled { get; init; } = true;
    public bool CodeReposEnabled { get; init; } = true;
    public bool KritaEnabled { get; init; } = true;
    public Dictionary<string, Dictionary<string, string>> PluginValues { get; init; } = [];
    public static Uri DefaultCatalog { get; } = new("https://raw.githubusercontent.com/zezba9000/SimpleAppHub.Catalogs/main/catalog.json");
    internal static readonly string DefaultFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleAppHub", "settings.json");

    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static HubSettings Defaults()
    {
        string root;
        if (OperatingSystem.IsLinux())
            root = Path.GetFullPath("SimpleAppHub", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        else if (OperatingSystem.IsMacOS())
            root = "/Applications/SimpleAppHub";
        else if (OperatingSystem.IsWindows())
            root = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "SimpleAppHub");
        else
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimpleAppHub", "apps");
        return new([DefaultCatalog.AbsoluteUri], [root], root, true);
    }

    public static string NormalizeRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Enter an absolute installation folder path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static Uri SampleCatalog { get; } = new(Path.Combine(AppContext.BaseDirectory, "Sample", "catalog.json"));

    public static Uri ParseCatalog(string address)
    {
        address = address.Trim();
        if (Path.IsPathFullyQualified(address))
            return new Uri(Path.GetFullPath(address));
        if (Uri.TryCreate(address, UriKind.Absolute, out Uri? uri))
        {
            if (uri.IsFile && !uri.IsUnc && Path.IsPathFullyQualified(uri.LocalPath))
                return new Uri(Path.GetFullPath(uri.LocalPath));
            if (uri.Scheme is "http" or "https") return new UriBuilder(uri) { Fragment = "" }.Uri;
        }
        throw new FormatException("Enter an HTTP(S) catalog URL or an absolute local path.");
    }

    public static bool SameCatalog(Uri a, Uri b) => a.IsFile && b.IsFile
        ? PathComparer.Equals(a.LocalPath, b.LocalPath)
        : a.AbsoluteUri == b.AbsoluteUri;

    public static HubSettings Load(string file, Action<string>? reportSaveError = null)
    {
        HubSettings PersistSeed(HubSettings seeded)
        {
            try { seeded.Save(file); }
            catch (Exception ex) when (reportSaveError != null && ex is IOException or UnauthorizedAccessException)
            {
                // A read-only settings file must not hide custom roots or feeds for this session.
                reportSaveError($"Could not save catalog defaults: {ex.Message}");
            }
            return seeded;
        }

        if (!File.Exists(file)) return PersistSeed(Defaults());
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var json = document.RootElement;
        HubSettings? settings = json.Deserialize<HubSettings>();
        if (settings?.Roots is not { Length: > 0 })
            throw new InvalidDataException("Settings contain no installation locations.");
        string[] roots = settings.Roots.Select(NormalizeRoot).Distinct(PathComparer).ToArray();
        string active = NormalizeRoot(settings.ActiveRoot);
        // Earlier versions stored a single Catalog path/URL (or "" for the sample).
        var addresses = settings.Catalogs ?? (json.TryGetProperty("Catalog", out var legacy) && legacy.ValueKind == JsonValueKind.String
            ? [legacy.GetString()!] : Array.Empty<string>());
        var catalogs = new List<Uri>();
        foreach (string address in addresses.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            var uri = ParseCatalog(address);
            if (!SameCatalog(uri, SampleCatalog) && !catalogs.Any(c => SameCatalog(c, uri))) catalogs.Add(uri);
        }
        if (!settings.DefaultCatalogSeeded && !catalogs.Any(c => SameCatalog(c, DefaultCatalog)))
            catalogs.Add(DefaultCatalog);
        var result = settings with
        {
            Catalogs = catalogs.Select(c => c.AbsoluteUri).ToArray(),
            Roots = roots, ActiveRoot = roots.FirstOrDefault(r => PathComparer.Equals(r, active)) ?? roots[0],
            DefaultCatalogSeeded = true, PluginValues = settings.PluginValues ?? []
        };
        return settings.DefaultCatalogSeeded ? result : PersistSeed(result);
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
