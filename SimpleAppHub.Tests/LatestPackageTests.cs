using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class LatestPackageTests
{
    public static Task RunAsync()
    {
        static AppPackage Package(string name, string? key) => new(name, new Uri($"https://example.test/{name}"), null) { UpdateKey = key };
        static AppVersion Release(string id, params AppPackage[] packages) => new(id, ReleaseChannel.Release, packages);
        var arm = Package("arm-new.zip", "arm64");
        var x64 = Package("x64-new.zip", "x64");
        var installed = new InstalledApp("id", "App", "old", "root", "launch")
            { TrackedChannel = ReleaseChannel.Release, PackageKey = "arm64", UniquePackageKey = true, PackageFileName = "arm-old.zip" };
        var next = Release("next", x64, arm);
        var versions = new[] { next with { Version = "beta", Channel = ReleaseChannel.Beta }, Release("newest", x64), next, Release("old", arm) };
        if (LatestPackages.Newest(installed, versions) != (next, arm) ||
            LatestPackages.Newest(installed with { Version = "next" }, versions) != null)
            throw new Exception("Update did not follow the latest release for the installed channel and target.");

        var chosen = Package("alternate.zip", null);
        var other = Package("standard.zip", null);
        var legacy = installed with { PackageKey = null, UniquePackageKey = false, PackageFileName = chosen.FileName };
        if (LatestPackages.Match(legacy, Release("new", other, chosen)) != chosen ||
            LatestPackages.Match(legacy, Release("different-target-only", other)) != null ||
            LatestPackages.Match(legacy, Release("ambiguous", chosen, chosen)) != null ||
            LatestPackages.Match(legacy with { UniquePackageKey = true }, Release("renamed", other)) != other)
            throw new Exception("Update lost the original package choice for a source without stable keys.");
        return Task.CompletedTask;
    }
}
