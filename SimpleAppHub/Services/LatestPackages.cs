using SimpleAppHub.Plugin;

namespace SimpleAppHub.Services;

internal static class LatestPackages
{
    // Older plugins may have no update keys. An unchanged filename can identify their target,
    // and a source offering only one package in both releases can rename that file.
    internal static AppPackage? Match(string? key, string? fileName, bool uniqueKey, AppVersion release)
    {
        var matches = release.Packages.Where(p => p.UpdateKey == key).ToArray();
        if (matches.Length == 1 && uniqueKey) return matches[0];
        var named = matches.Where(p => p.FileName == fileName).ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    internal static AppPackage? Match(InstalledApp app, AppVersion release) =>
        Match(app.PackageKey, app.PackageFileName, app.UniquePackageKey, release);

    internal static (AppVersion Version, AppPackage Package)? Newest(InstalledApp installed, IReadOnlyList<AppVersion> versions)
    {
        foreach (var version in versions.Where(v => v.Channel == installed.TrackedChannel))
        {
            // Catalog order, not a version-string comparison, also works for builds identified by dates or hashes.
            if (version.Version == installed.Version) return null;
            if (Match(installed, version) is { } package) return (version, package);
        }
        throw new InvalidOperationException($"No {installed.TrackedChannel} release offers the installed package target.");
    }
}
