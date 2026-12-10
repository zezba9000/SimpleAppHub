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
            var installer = new AppInstaller();
            var request = new InstallRequest(app, version, package, root.FullName) { CatalogKey = catalogKey ?? $"plugin:{source.Id}" };
            await installer.InstallAsync(request, source);
            var installed = new AppInstaller().ListInstalled(root.FullName).Single();
            var launch = Path.GetFullPath(Path.Combine(root.FullName, app.Name, version.Version, package.PortableLaunchPath!));
            if (installed.AppId != app.Id || installed.CatalogKey != request.CatalogKey || installed.Version != version.Version ||
                installed.LaunchFile != launch || !File.Exists(launch))
                throw new InvalidDataException($"Installed {app.Name} metadata does not match the selected portable build.");
            await installer.UninstallAsync(installed);
            if (installer.ListInstalled(root.FullName).Count != 0 || File.Exists(launch))
                throw new IOException($"{app.Name} was not removed.");
            Console.WriteLine($"Verified install, metadata rediscovery and uninstall of {app.Name} {version.Version} without launching it.");
        }
        finally { root.Delete(true); }
    }
}
