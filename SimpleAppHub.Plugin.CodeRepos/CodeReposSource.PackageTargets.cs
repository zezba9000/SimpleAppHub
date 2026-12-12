using System.Runtime.InteropServices;
using System.Text.Json;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Plugin.CodeRepos;

public partial class CodeReposSource
{
    private void AddPackageTargets(JsonElement targets, string path, List<AppPackage> packages,
        HashSet<(string OS, Architecture Arch, Uri Uri)> offers, CancellationToken token)
    {
        // A Uri built directly from a filesystem path can double-escape relative URLs
        // (e.g. "%20" becomes "%2520"). Mapped references are URLs even for local feeds.
        var baseUri = _catalogUri.IsFile ? new Uri(_catalogUri.AbsoluteUri) : _catalogUri;
        foreach (var (target, entry, entryPath) in TargetEntries(targets, path))
        {
            token.ThrowIfCancellationRequested();
            var url = entry;
            var urlPath = entryPath;
            string? launch = null;
            if (entry.ValueKind == JsonValueKind.Object)
            {
                ValidateTargetFields(entry, "url", entryPath);
                url = Property(entry, "url", entryPath);
                urlPath += ".url";
                if (entry.TryGetProperty("launch", out var value))
                    launch = ValidateLaunchPath(value, entryPath + ".launch");
            }
            var (uri, name) = ResolvePackage(url, urlPath, baseUri);
            var format = MappedFormat(name, target.OS, urlPath);
            if (!offers.Add((target.OS, target.Architecture, uri)))
                throw Invalid(urlPath, $"duplicate package URL for '{target.OS} {target.Architecture}'");
            if (target.OS == _host.OS)
                packages.Add(MappedPackage(target, name, uri, format, launch));
        }
    }

    private AppPackage MappedPackage(PackageTarget target, string name, Uri url, PortableArchiveFormat format, string? launch) =>
        new(name, url, target.WarningOn(_host))
        {
            UpdateKey = target.UpdateKey(format), PortableLaunchPath = launch, ArchiveFormat = format,
            TargetLabel = $"{target.OS} {target.Architecture.ToString().ToLowerInvariant()}"
        };

    private static IEnumerable<(PackageTarget Target, JsonElement Value, string Path)> TargetEntries(JsonElement targets, string path)
    {
        var families = new HashSet<string>();
        foreach (var family in ObjectProperties(targets, path))
        {
            string familyPath = $"{path}.{family.Name}";
            var os = PackageTarget.NormalizeOS(family.Name) ?? throw Invalid(familyPath, "unknown OS family (expected win, mac or lin)");
            if (!families.Add(os)) throw Invalid(familyPath, $"duplicate OS family '{os}'");
            var arches = new HashSet<Architecture>();
            foreach (var arch in ObjectProperties(family.Value, familyPath))
            {
                string entryPath = $"{familyPath}.{arch.Name}";
                var architecture = PackageTarget.MappedArchitecture(arch.Name) ?? throw Invalid(entryPath, "expected x86, x64, arm or arm64");
                if (!arches.Add(architecture)) throw Invalid(entryPath, $"duplicate target '{os} {architecture}'");
                yield return (new PackageTarget(os, architecture), arch.Value, entryPath);
            }
        }
    }

    private static void ValidateTargetFields(JsonElement entry, string selector, string path)
    {
        // A misspelt launch property must not silently enable metadata and package hooks.
        foreach (var field in ObjectProperties(entry, path))
            if (field.Name != selector && field.Name != "launch")
                throw Invalid($"{path}.{field.Name}", "unknown package target property");
    }

    private static JsonElement.ObjectEnumerator ObjectProperties(JsonElement item, string path) =>
        item.ValueKind == JsonValueKind.Object ? item.EnumerateObject() : throw Invalid(path, "expected an object");

    private static PortableArchiveFormat MappedFormat(string name, string os, string path)
    {
        // Inspect only the decoded final URL path segment, never the query or fragment.
        if (name.Any(c => c is '/' or '\\' || char.IsControl(c)))
            throw Invalid(path, "expected a package filename");
        if (name.Length > ".zip".Length && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return PortableArchiveFormat.Zip;
        if (name.Length > ".tar.gz".Length && name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            if (os != "Linux")
                throw Invalid(path, "tar.gz packages require a Linux target");
            return PortableArchiveFormat.TarGz;
        }
        throw Invalid(path, "expected a .zip or portable Linux .tar.gz filename");
    }

    private static string ValidateLaunchPath(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid(path, "expected a relative launch path");
        var launch = value.GetString()!;
        if (!PortableLaunchPath(launch))
            throw Invalid(path, "expected a relative launch path without traversal or reserved components");
        return launch;
    }

    // Match the installer’s portable component rules on every host; Path.IsPathRooted alone is OS-specific.
    private static bool PortableLaunchPath(string path) => path.Split('/', '\\').All(PortableComponent);

    private static bool PortableComponent(string part)
    {
        if (string.IsNullOrWhiteSpace(part) || part.EndsWith('.') || part.EndsWith(' ') ||
            part.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) ||
            part.StartsWith(".simpleapphub-", StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                "0123456789¹²³".Contains(stem[3]));
    }
}
