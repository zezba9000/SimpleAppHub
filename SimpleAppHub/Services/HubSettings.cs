using System.Text.Json;

namespace SimpleAppHub.Services;

// Only user-added catalogs are persisted. The bundled catalog is always present.
internal sealed record HubSettings(string[] Catalogs, string[] Roots, string ActiveRoot)
{
    internal static readonly string DefaultFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleAppHub", "settings.json");

    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static HubSettings Defaults()
    {
        string root = OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "SimpleAppHub")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimpleAppHub", "apps");
        return new([], [root], root);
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

    public static HubSettings Load(string file)
    {
        if (!File.Exists(file)) return Defaults();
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
        return new(catalogs.Select(c => c.AbsoluteUri).ToArray(), roots, roots.FirstOrDefault(r => PathComparer.Equals(r, active)) ?? roots[0]);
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
