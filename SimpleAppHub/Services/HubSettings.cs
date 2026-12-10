using System.Text.Json;

namespace SimpleAppHub.Services;

internal sealed record HubSettings(string Catalog, string[] Roots, string ActiveRoot)
{
    internal static readonly string DefaultFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleAppHub", "settings.json");

    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static HubSettings Defaults()
    {
        string root = OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "SimpleAppHub")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimpleAppHub", "apps");
        return new("", [root], root);
    }

    public static string NormalizeRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Enter an absolute installation folder path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public Uri CatalogUri()
    {
        if (string.IsNullOrWhiteSpace(Catalog))
            return new Uri(Path.Combine(AppContext.BaseDirectory, "Sample", "catalog.json"));
        if (Path.IsPathFullyQualified(Catalog))
            return new Uri(Path.GetFullPath(Catalog));
        if (Uri.TryCreate(Catalog, UriKind.Absolute, out Uri? uri) && (uri.Scheme is "http" or "https" || uri.IsFile))
            return uri;
        throw new FormatException("Enter an HTTP(S) catalog URL or an absolute local path.");
    }

    public static HubSettings Load(string file)
    {
        if (!File.Exists(file)) return Defaults();
        HubSettings? settings = JsonSerializer.Deserialize<HubSettings>(File.ReadAllText(file));
        if (settings?.Roots is not { Length: > 0 })
            throw new InvalidDataException("Settings contain no installation locations.");
        string[] roots = settings.Roots.Select(NormalizeRoot).Distinct(PathComparer).ToArray();
        string active = NormalizeRoot(settings.ActiveRoot);
        return settings with { Roots = roots, ActiveRoot = roots.FirstOrDefault(r => PathComparer.Equals(r, active)) ?? roots[0] };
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
