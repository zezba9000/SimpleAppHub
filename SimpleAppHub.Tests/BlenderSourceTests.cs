using System.Net;
using System.Runtime.InteropServices;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.Blender;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class BlenderSourceTests
{
    private const string Root = "https://download.blender.org/release/";
    private const string WindowsStem = "blender-5.3.1-windows-x64";

    public static async Task RunAsync()
    {
        using var server = new ReleaseIndex();
        using var client = new HttpClient(server);
        var source = new BlenderSource(client, "windows", Architecture.X64);
        var app = (await source.GetCatalogAsync()).Single();
        Check(app.Id == "blender" && app.Name == "Blender" && source.Id == "blender" && server.Requests == 0,
            "The Blender catalog should be available offline before selecting the app.");
        await Throws<KeyNotFoundException>(() => source.GetVersionsAsync(app with { Id = "missing" }));
        await Throws<OperationCanceledException>(() => source.GetVersionsAsync(app, new CancellationToken(true)));

        var snapshots = await Task.WhenAll(source.GetVersionsAsync(app), source.GetVersionsAsync(app));
        Check(server.Requests == 7, "Expected one root index and the six newest series, even with concurrent callers.");
        var releases = snapshots[0];
        Check(releases.Select(v => v.Version).SequenceEqual(["5.3.1", "4.5.10", "4.5.9"]) &&
            releases.All(v => v.Channel == ReleaseChannel.Release), "Expected distinct stable versions in numeric order.");
        var packages = releases[0].Packages;
        Check(packages.Count == 2 && packages[0].FileName == WindowsStem + ".zip" &&
            packages[0].PlatformWarning is null && packages[1].FileName.EndsWith("-arm64.zip") &&
            !string.IsNullOrEmpty(packages[1].PlatformWarning), "Offer both Windows ZIPs with the native architecture first.");
        var zip = packages[0];
        Check(zip.PortableLaunchPath == WindowsStem + "/blender.exe" && zip.ArchiveFormat == PortableArchiveFormat.Zip &&
            zip.DownloadUri == new Uri(Root + "Blender5.3/" + WindowsStem + ".zip"), "Wrong upstream Windows layout.");

        await Throws<InvalidDataException>(() => source.OpenPackageAsync(zip with { DownloadUri = new Uri("https://other.invalid/file") }));
        Check(server.Requests == 7, "An unofficial download URL was requested.");
        var temp = Directory.CreateTempSubdirectory("SimpleAppHub-blender-").FullName;
        try
        {
            var installer = new AppInstaller();
            var installed = await installer.InstallAsync(new InstallRequest(app, releases[0], zip, temp), source);
            Check(File.ReadAllText(installed.LaunchFile) == "fixture" &&
                installer.ListInstalled(temp).Single().LaunchFile == installed.LaunchFile,
                "The hub could not install and rediscover the upstream ZIP without metadata.xml.");
            await installer.UninstallAsync(installed);
        }
        finally { Directory.Delete(temp, true); }

        server.Offline = true;
        await Throws<HttpRequestException>(() => source.RefreshCatalogAsync());
        Check((await source.GetVersionsAsync(app)).First().Version == "5.3.1", "A failed refresh discarded the good snapshot.");
        server.Offline = false;
        server.AddPatch = true;
        await source.RefreshCatalogAsync();
        Check((await source.GetVersionsAsync(app)).First().Version == "5.3.2", "Explicit refresh didn't replace the cached versions.");

        var linux = new BlenderSource(client, "linux", Architecture.Arm64);
        server.Offline = true;
        await Throws<HttpRequestException>(() => linux.GetVersionsAsync(app));
        server.Offline = false;
        var linuxVersions = await linux.GetVersionsAsync(app);
        var tar = linuxVersions.First().Packages.Single();
        Check(linuxVersions.Select(v => v.Version).SequenceEqual(["5.3.1", "4.5.10", "4.5.9"]) &&
            tar.ArchiveFormat == PortableArchiveFormat.TarXz && tar.FileName == "blender-5.3.1-linux-x64.tar.xz" &&
            tar.PortableLaunchPath == "blender-5.3.1-linux-x64/blender" && !string.IsNullOrEmpty(tar.PlatformWarning),
            "Linux should retry after failure and only expose upstream Linux tar.xz files.");

        var count = server.Requests;
        var mac = new BlenderSource(client, null, Architecture.Arm64);
        Check((await mac.GetVersionsAsync(app)).Count == 0 && server.Requests == count, "Do not offer unsupported macOS DMGs.");
    }

    // nginx's autoindex links are authoritative; text may be truncated for long filenames.
    private static string Index(params string[] names) => "<html><body><pre>" + string.Join('\n',
        names.Prepend("../").Select(name => $"<a href=\"{name}\">{name[..Math.Min(16, name.Length)]}</a>    08-Dec-2026 10:09   -")) +
        "</pre></body></html>";

    private sealed class ReleaseIndex : HttpMessageHandler
    {
        public int Requests;
        public bool Offline, AddPatch;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (Offline) return new(HttpStatusCode.ServiceUnavailable);
            var url = request.RequestUri!.AbsoluteUri;
            if (url == Root + "Blender5.3/" + WindowsStem + ".zip")
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(HubFixture.Zip((WindowsStem + "/blender.exe", "fixture"))) };
            string html = url switch
            {
                Root => Index("Blender2.93/", "Blender3.6/", "Blender4.2/", "Blender4.3/", "Blender4.4/",
                    "Blender4.5/", "Blender5.1/", "Blender5.3/", "Blender5.3/", "Blender5.4beta/", "BlenderBenchmark2.0/",
                    "https://other.invalid/Blender7.0/"),
                Root + "Blender5.3/" => Index(WindowsStem + ".msi", WindowsStem + ".msix", WindowsStem + ".zip",
                    WindowsStem + ".zip", "blender-5.3.1-windows-arm64.zip", "blender-5.3.1-linux-x64.tar.xz",
                    "blender-5.3.1-macos-arm64.dmg", "blender-5.3.1.sha256", "blender-5.3.2-rc1-windows-x64.zip",
                    "../blender-5.3.42-windows-x64.zip", "blender-4.5.99-windows-x64.zip", "blender-5.3.8-linux-x64.zip",
                    AddPatch ? "blender-5.3.2-windows-x64.zip" : "trace"),
                Root + "Blender4.5/" => Index("blender-4.5.9-windows-x64.zip", "blender-4.5.10-windows-x64.zip",
                    "blender-4.5.9-linux-x64.tar.xz", "blender-4.5.10-linux-x64.tar.xz"),
                Root + "Blender4.2/" or Root + "Blender4.3/" or Root + "Blender4.4/" or Root + "Blender5.1/" => Index(),
                _ => throw new InvalidOperationException($"Unexpected Blender request: {url}")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(html) };
        }
    }

    private static async Task Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
