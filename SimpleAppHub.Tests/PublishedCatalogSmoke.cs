using System.Diagnostics;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

// Explicit opt-in: exercises the public catalog and release, not the offline fixtures.
internal static class PublishedCatalogSmoke
{
    public static async Task RunAsync()
    {
        var uri = HubSettings.Defaults().Catalogs.Select(HubSettings.ParseCatalog)
            .Single(u => HubSettings.SameCatalog(u, HubSettings.DefaultCatalog));
        using var client = new HttpClient();
        var source = new CodeReposSource(client, uri);
        var app = (await source.GetCatalogAsync()).Single(a => a.Id == "simpleapphub.testapp");
        var versions = await source.GetVersionsAsync(app);
        var version = versions.First(v => v.Channel == ReleaseChannel.Release && v.Packages.Any(p => p.PlatformWarning == null));
        var package = version.Packages.First(p => p.PlatformWarning == null);
        var root = Directory.CreateTempSubdirectory("SimpleAppHub-published-");
        try
        {
            var installer = TestHost.Installer(root.FullName);
            Console.WriteLine($"Installing {app.Name} {version.Version} from {package.DownloadUri}");
            var installed = await installer.InstallAsync(new InstallRequest(app, version, package, root.FullName), source);
            if (!File.Exists(installed.LaunchFile) || !TestHost.Installer(root.FullName).ListInstalled(root.FullName).Contains(installed))
                throw new InvalidDataException("The published package was not installed or rediscovered.");
            if (OperatingSystem.IsWindows())
                await VerifyWindowsLaunchAsync(installed.LaunchFile);
            await installer.UninstallAsync(installed);
            if (File.Exists(installed.LaunchFile) || installer.ListInstalled(root.FullName).Count != 0)
                throw new InvalidDataException("The test app was not removed.");
            Console.WriteLine("Published TestApp installed and uninstalled successfully.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyWindowsLaunchAsync(string launchFile)
    {
        using var process = Process.Start(new ProcessStartInfo(launchFile)
        {
            WorkingDirectory = Path.GetDirectoryName(launchFile)!,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("Could not launch the installed test app.");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!process.HasExited)
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero && process.MainWindowTitle == "SimpleAppHub.TestApp")
                {
                    if (!process.CloseMainWindow()) throw new InvalidOperationException("Could not close the test window.");
                    await process.WaitForExitAsync(timeout.Token);
                    if (process.ExitCode == 0) return;
                    break;
                }
                await Task.Delay(100, timeout.Token);
            }
            throw new InvalidOperationException($"Published app exited with code {process.ExitCode}.");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }
}
