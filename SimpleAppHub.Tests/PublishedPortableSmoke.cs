using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class PublishedPortableSmoke
{
    // Opt-in: use the same source, installer and on-disk discovery as the desktop.
    // Do not launch the downloaded program to learn its version.
    internal static async Task RunAsync(IAppSourcePlugin source, ReleaseChannel channel, string? appId = null, string? catalogKey = null)
    {
        var app = (await source.GetCatalogAsync()).Single(a => appId == null || a.Id == appId);
        var versions = await source.GetVersionsAsync(app, channel);
        var version = versions.FirstOrDefault(v => v.Channel == channel && v.Packages.Any(p => p.PlatformWarning == null))
            ?? throw new InvalidOperationException($"{app.Name} has no native portable build in the {channel} channel for this host.");
        var package = version.Packages.First(p => p.PlatformWarning == null);
        Console.WriteLine($"Testing {app.Name} {version.Version}: {package.DownloadUri}");
        var root = Directory.CreateTempSubdirectory($"Hub-{app.Name}-");
        try
        {
            var installer = TestHost.Installer(root.FullName);
            var request = new InstallRequest(app, version, package, root.FullName) { CatalogKey = catalogKey ?? $"plugin:{source.Id}" };
            var created = await installer.InstallAsync(request, source);
            var installed = TestHost.Installer(root.FullName).ListInstalled(root.FullName).Single();
            var dir = Path.Combine(root.FullName, app.Name, version.Version);
            var launch = installed.LaunchFile;
            var relativeLaunch = Path.GetRelativePath(dir, launch);
            var manifestLaunch = source.MenuPolicy == AppMenuPolicy.ManifestOrCatalog ? InstallerFiles.ReadOptionalLaunch(dir) : null;
            if (created != installed || installed.AppId != app.Id || installed.CatalogKey != request.CatalogKey || installed.Version != version.Version ||
                !File.Exists(launch) || !(relativeLaunch == manifestLaunch || IsPromotedLaunch(package.PortableLaunchPath!, relativeLaunch)))
                throw new InvalidDataException($"Installed {app.Name} metadata does not match the selected portable build.");
            var entries = Directory.EnumerateFileSystemEntries(dir).Where(p => Path.GetFileName(p) != InstallerFiles.Marker).Take(2).ToArray();
            if (entries is [var only] && Directory.Exists(only) && !only.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                !File.GetAttributes(only).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"The portable build still has an enclosing directory: {only}");
            var menuDir = TestHost.MenuDirectory(root.FullName);
            var shortcut = OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
                ? Directory.EnumerateFiles(menuDir, OperatingSystem.IsWindows() ? "*.lnk" : "*.desktop", SearchOption.AllDirectories).Single() : null;
            await installer.UninstallAsync(installed);
            if (installer.ListInstalled(root.FullName).Count != 0 || File.Exists(launch) || File.Exists(shortcut))
                throw new IOException($"{app.Name} was not removed.");
            Console.WriteLine($"Verified install, metadata rediscovery ({relativeLaunch}){(shortcut != null ? ", menu shortcut" : "")} and uninstall of {app.Name} {version.Version} without launching it.");
        }
        finally { root.Delete(true); }
    }

    private static bool IsPromotedLaunch(string archiveLaunch, string installedLaunch)
    {
        // Upstream archives can gain siblings between versions. Match the published launch path
        // with only leading directories removed; a .app component must remain in the path.
        var archive = archiveLaunch.Replace('\\', '/').Split('/');
        var installed = installedLaunch.Replace('\\', '/').Split('/');
        int removed = archive.Length - installed.Length;
        return removed >= 0 && archive.Skip(removed).SequenceEqual(installed) &&
            !archive.Take(removed).Any(part => part.EndsWith(".app", StringComparison.OrdinalIgnoreCase));
    }
}
