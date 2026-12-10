using System.Runtime.InteropServices;
using System.Text.Json;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Plugin.CodeRepos;

public partial class CodeReposSource
{
    private void AddPackageTargets(JsonElement targets, string path, List<AppPackage> packages,
        HashSet<(string OS, Architecture Arch, Uri Uri)> offers, CancellationToken token)
    {
        var families = new HashSet<string>();
        // A Uri built directly from a filesystem path can double-escape relative URLs
        // (e.g. "%20" becomes "%2520"). Mapped references are URLs even for local feeds.
        var baseUri = _catalogUri.IsFile ? new Uri(_catalogUri.AbsoluteUri) : _catalogUri;
        foreach (var family in ObjectProperties(targets, path))
        {
            var familyPath = $"{path}.{family.Name}";
            var os = PackageTarget.NormalizeOS(family.Name) ?? throw Invalid(familyPath, "unknown OS family (expected win, mac or lin)");
            if (!families.Add(os))
                throw Invalid(familyPath, $"duplicate OS family '{os}'");
            var architectures = new HashSet<Architecture>();
            foreach (var entry in ObjectProperties(family.Value, familyPath))
            {
                token.ThrowIfCancellationRequested();
                var entryPath = $"{familyPath}.{entry.Name}";
                var arch = PackageTarget.MappedArchitecture(entry.Name) ?? throw Invalid(entryPath, "expected x86, x64, arm or arm64");
                if (!architectures.Add(arch))
                    throw Invalid(entryPath, $"duplicate target '{os} {arch}'");

                var url = entry.Value;
                var urlPath = entryPath;
                string? launch = null;
                if (entry.Value.ValueKind == JsonValueKind.Object)
                {
                    // A misspelt launch property must not silently enable metadata and package hooks.
                    foreach (var property in entry.Value.EnumerateObject())
                        if (property.Name is not ("url" or "launch"))
                            throw Invalid($"{entryPath}.{property.Name}", "unknown package target property");
                    url = Property(entry.Value, "url", entryPath);
                    urlPath += ".url";
                    if (entry.Value.TryGetProperty("launch", out var value))
                        launch = ValidateLaunchPath(value, entryPath + ".launch");
                }
                var (uri, name) = ResolvePackage(url, urlPath, baseUri);
                var format = MappedFormat(name, os, launch, urlPath);
                if (!offers.Add((os, arch, uri)))
                    throw Invalid(urlPath, $"duplicate package URL for '{os} {arch}'");
                // Validate every target before publishing a snapshot, including other OS families.
                if (os == _host.OS)
                {
                    var target = new PackageTarget(os, arch);
                    packages.Add(new AppPackage(name, uri, target.WarningOn(_host))
                    {
                        UpdateKey = target.UpdateKey(format), PortableLaunchPath = launch, ArchiveFormat = format,
                        TargetLabel = $"{os} {entry.Name.ToLowerInvariant()}"
                    });
                }
            }
        }
    }

    private static JsonElement.ObjectEnumerator ObjectProperties(JsonElement item, string path) =>
        item.ValueKind == JsonValueKind.Object ? item.EnumerateObject() : throw Invalid(path, "expected an object");

    private static PortableArchiveFormat MappedFormat(string name, string os, string? launch, string path)
    {
        // Inspect only the decoded final URL path segment, never the query or fragment.
        if (name.Any(c => c is '/' or '\\' || char.IsControl(c)))
            throw Invalid(path, "expected a package filename");
        if (name.Length > ".zip".Length && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return PortableArchiveFormat.Zip;
        if (name.Length > ".tar.gz".Length && name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            if (os != "Linux" || launch == null)
                throw Invalid(path, "tar.gz packages require a Linux target with an explicit launch path");
            return PortableArchiveFormat.TarGz;
        }
        throw Invalid(path, "expected a .zip or portable Linux .tar.gz filename");
    }

    private static string ValidateLaunchPath(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid(path, "expected a relative launch path");
        var launch = value.GetString()!;
        // Match the installer’s portable component rules on every host; Path.IsPathRooted alone is OS-specific.
        foreach (var part in launch.Split('/', '\\'))
        {
            if (string.IsNullOrWhiteSpace(part) || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c)) ||
                part.StartsWith(".simpleapphub-", StringComparison.OrdinalIgnoreCase))
                throw Invalid(path, "expected a relative launch path without traversal or reserved components");
            var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    "0123456789¹²³".Contains(stem[3])))
                throw Invalid(path, $"reserved device name '{part}'");
        }
        return launch;
    }
}
