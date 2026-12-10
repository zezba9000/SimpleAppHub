using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.Blender;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class PublishedBlenderSmoke
{
    // Opt-in: downloads a full upstream release (hundreds of MB) outside the offline suite.
    internal static async Task RunAsync(ReleaseChannel channel = ReleaseChannel.Release)
    {
        using var client = new HttpClient();
        IAppSourcePlugin source = new BlenderSource(client);
        var app = (await source.GetCatalogAsync()).Single();
        var versions = await source.GetVersionsAsync(app, channel);
        var version = versions.FirstOrDefault(v => v.Packages.Any(p => p.PlatformWarning == null))
            ?? throw new InvalidOperationException($"Blender has no native portable build in the {channel} channel for this host.");
        var package = version.Packages.First(p => p.PlatformWarning == null);
        Console.WriteLine($"Testing Blender {version.Version}: {package.DownloadUri}");
        var root = Directory.CreateTempSubdirectory("Hub-Blender-");
        try
        {
            var installer = new AppInstaller();
            var request = new InstallRequest(app, version, package, root.FullName) { CatalogKey = "plugin:blender" };
            await installer.InstallAsync(request, source);
            var installed = new AppInstaller().ListInstalled(root.FullName).Single();
            var launch = Path.GetFullPath(Path.Combine(root.FullName, app.Name, version.Version, package.PortableLaunchPath!));
            if (installed.AppId != app.Id || installed.CatalogKey != request.CatalogKey || installed.Version != version.Version ||
                installed.LaunchFile != launch || !File.Exists(launch))
                throw new InvalidDataException("Installed Blender metadata does not match the selected portable release.");
            await installer.UninstallAsync(installed);
            if (installer.ListInstalled(root.FullName).Count != 0) throw new IOException("Blender was not removed");
            Console.WriteLine($"Verified install, metadata rediscovery and uninstall of Blender {version.Version} without launching it.");
        }
        finally { root.Delete(true); }
    }
}
