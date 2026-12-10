using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class PackageMappingTests
{
    private static readonly Uri Feed = new("https://store.invalid/catalog/feed.json");
    private static readonly PackageHost Windows = new("Windows", Architecture.X64, new Version(10, 0, 22621));

    public static async Task RunAsync()
    {
        using var fixture = new HubFixture();
        await HostFamiliesAsync();
        await UpdateKeysAsync();
        await InvalidMappingsAsync(fixture.DirectoryPath);
        await CacheReplacementAsync(fixture.DirectoryPath);
        await ZipLifecycleAsync(fixture);
    }

    private static async Task HostFamiliesAsync()
    {
        // Put packageTargets first in the JSON. Legacy offers must still come first in the combined list.
        var catalog = Catalog(Release("3", """
            "packageTargets":{
              "win":{"ARM64":{"url":"arm64/Custom%20Name.ZIP?token=test","launch":"bin/App.exe"},
                     "x64":"x64/Custom%20Name.ZIP"},
              "mac":{"arm":"upstream/win11-x64.zip","x64":{"url":"https://mirror.invalid/Mac.zip","launch":"Demo.app/Contents/MacOS/Demo"}},
              "lin":{"x86":{"url":"upstream/Linux.tar.gz","launch":"bin/app"},"x64":{"url":"upstream/Desktop.zip"}}},
            "packages":["ignored/readme.zip","legacy/win11-x64.zip","legacy/macosX-arm64.zip","legacy/linuxX-x64.zip"]
            """),
            Release("2", """ "packageTargets":{"WINDOWS":{"x86":"w.zip"},"osx":{"x86":"m.zip","arm64":"./m.zip"},"Linux":{"x86":"l.zip"}} """),
            Release("1", """ "packages":["winX-arm.zip","macosX-arm.zip","linuxX-arm.zip"] """));
        using var client = Client(request => request.RequestUri == Feed ? Json(catalog)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsoluteUri) });

        foreach (var (host, legacy, other, native, alias, old) in new[]
        {
            (Windows, "win11-x64.zip", "Custom Name.ZIP", "Custom Name.ZIP", "w.zip", "winX-arm.zip"),
            (new PackageHost("macOS", Architecture.X64, new Version(15, 2)), "macosX-arm64.zip", "win11-x64.zip", "Mac.zip", "m.zip", "macosX-arm.zip"),
            (new PackageHost("Linux", Architecture.X64, new Version(6, 8)), "linuxX-x64.zip", "Linux.tar.gz", "Desktop.zip", "l.zip", "linuxX-arm.zip")
        })
        {
            var source = new CodeReposSource(client, Feed, host);
            var app = (await source.GetCatalogAsync()).Single();
            var releases = await source.GetVersionsAsync(app);
            Check(releases.Select(v => v.Version).SequenceEqual(["3", "2", "1"]), "Version order changed.");
            var packages = releases[0].Packages;
            Check(packages.Select(p => p.FileName).SequenceEqual([legacy, other, native]), $"Wrong offers for {host.OS}.");
            Check(packages[0].DisplayName == legacy && packages[0].PortableLaunchPath == null, "Legacy package changed.");
            Check(packages[1].PlatformWarning != null && packages[2].PlatformWarning == null, "Mapped architecture warning is wrong.");
            Check(packages[2].TargetLabel == $"{host.OS} x64" && packages[1].DisplayName != packages[2].DisplayName,
                "Explicit offers did not distinguish architectures while retaining published filenames.");
            Check(releases[1].Packages.Count != 0 && releases[1].Packages.All(p => p.FileName == alias) && releases[2].Packages.Single().FileName == old,
                "Target-only OS alias or legacy-only release was not retained.");
            if (host.OS == "Windows")
            {
                Check(packages[0].PlatformWarning == null && packages[1].PortableLaunchPath == "bin/App.exe" &&
                    packages[2].PortableLaunchPath == null, "Win11 matching or explicit ZIP launch changed.");
                Check(packages[1].DownloadUri == new Uri(Feed, "arm64/Custom%20Name.ZIP?token=test") &&
                    packages[2].DownloadUri == new Uri(Feed, "x64/Custom%20Name.ZIP"), "Same-name offers lost their independent URLs.");
                foreach (var package in packages.Skip(1))
                {
                    using var stream = await source.OpenPackageAsync(package);
                    using var reader = new StreamReader(stream);
                    Check(await reader.ReadToEndAsync() == package.DownloadUri.AbsoluteUri, "Opened the wrong same-name download.");
                }
            }
            else if (host.OS == "macOS")
            {
                Check(packages[2].DownloadUri == new Uri("https://mirror.invalid/Mac.zip"), "Absolute mapped URL changed.");
                var universal = releases[1].Packages;
                Check(universal.Count == 2 && universal[0].DownloadUri == universal[1].DownloadUri &&
                    universal[0].DisplayName != universal[1].DisplayName, "A shared ZIP should support multiple explicit architecture labels.");
            }
            else
                Check(packages[1].ArchiveFormat == PortableArchiveFormat.TarGz && packages[1].PortableLaunchPath == "bin/app" &&
                    packages[2].ArchiveFormat == PortableArchiveFormat.Zip && packages[2].PortableLaunchPath == null,
                    "Mapped Linux archive formats or launch paths changed.");
        }
    }

    private static async Task UpdateKeysAsync()
    {
        var catalog = Catalog(
            Release("3", """
                "packageTargets":{
                  "win":{"x64":{"url":"v3/tool-3.zip","launch":"tool-3/app"},"arm64":"v3/tool-3.zip"},
                  "lin":{"x64":{"url":"tool-3.tar.gz","launch":"app"}},
                  "mac":{"x64":"mac-3.zip"}}
                """),
            Release("2", """ "packageTargets":{"WINDOWS":{"X64":"mirror/tool-2.zip"},"linux":{"x64":"tool-2.zip"},"osx":{"x64":"mac-2.zip"}} """),
            Release("1", """ "packages":["WINX-X64.ZIP","windows011-x64.zip","win11.0-x64.zip","winX-arm64.zip","linux-x64.zip","macosX-x64.zip"] """));
        using var client = Client(_ => Json(catalog));
        async Task<string?[][]> Keys(PackageHost host)
        {
            var source = new CodeReposSource(client, Feed, host);
            var versions = await source.GetVersionsAsync((await source.GetCatalogAsync()).Single());
            return versions.Select(v => v.Packages.Select(p => p.UpdateKey).ToArray()).ToArray();
        }

        var win = await Keys(Windows);
        Check(win[0].SequenceEqual(["windows-x64-zip", "windows-arm64-zip"]) && win[1].Single() == win[0][0] &&
            win[2].SequenceEqual([win[0][0], "windows11-x64-zip", "windows11.0-x64-zip", win[0][1]]),
            "Windows keys must track the declared architecture and OS constraint across aliases, renames and catalog syntax.");
        var linux = await Keys(new("Linux", Architecture.X64, new Version(6, 8)));
        Check(linux.Select(p => p.Single()).SequenceEqual(["linux-x64-targz", "linux-x64-zip", "linux-x64-zip"]),
            "Linux keys must distinguish archive formats on the same target.");
        var mac = await Keys(new("macOS", Architecture.X64, new Version(15, 2)));
        Check(mac.All(p => p.Single() == "macos-x64-zip"), "mac, macos and osx must keep the same target key.");
    }

    private static async Task InvalidMappingsAsync(string directory)
    {
        var invalid = new List<string>
        {
            "", """ "packages":null,"packageTargets":{} """, """ "packageTargets":[] """,
            """ "packageTargets":{"android":{"arm":"A.zip"}} """, """ "packageTargets":{"lin":[]} """,
            """ "packageTargets":{"lin":{"aarch64":"A.zip"}} """, """ "packageTargets":{"lin":{"1":"A.zip"}} """,
            """ "packageTargets":{"lin":{"arm":"A.zip"},"Linux":{"x64":"B.zip"}} """,
            """ "packageTargets":{"lin":{"x64":"A.zip","X64":"B.zip"}} """,
            """ "packageTargets":{"lin":{"x64":"A.zip","x64":"B.zip"}} """,
            """ "packages":["linuxX-x64.zip"],"packageTargets":{"lin":{"x64":"./linuxX-x64.zip"}} """,
            """ "packages":["a/linuxX-x64.zip","b/linuxX-x64.zip"] """, // Legacy filename uniqueness is unchanged.
            """ "packageTargets":{"lin":{"arm":null}} """, """ "packageTargets":{"lin":{"arm":{}}} """,
            """ "packageTargets":{"lin":{"arm":{"url":"A.zip","Launch":"bin/app"}}} """,
            """ "packageTargets":{"lin":{"arm":{"url":4}}} """, """ "packageTargets":{"lin":{"arm":{"url":"A.zip","launch":null}}} """,
            """ "packageTargets":{"lin":{"arm":"file:///not-local/app.zip"}} """,
            """ "packageTargets":{"lin":{"arm":"ftp://mirror.invalid/file.zip"}} """,
            """ "packageTargets":{"lin":{"arm":"download?filename=A.zip"}} """,
            """ "packageTargets":{"lin":{"arm":"A.zip.exe#looks-like.zip"}} """,
            """ "packageTargets":{"lin":{"arm":"dir.zip/"}} """, """ "packageTargets":{"lin":{"arm":".zip"}} """,
            """ "packageTargets":{"lin":{"arm":"bad%5Cpath.zip"}} """,
            """ "packageTargets":{"lin":{"arm":"A.tar.gz"}} """,
            """ "packageTargets":{"lin":{"arm":{"url":"A.tar.xz","launch":"app"}}} """,
            """ "packageTargets":{"mac":{"arm":{"url":"A.tar.gz","launch":"app"}}} """
        };
        foreach (var launch in new[] { "", "../app", "dir\\..\\app", "./app", "/bin/app", "C:\\bin\\app", "C:app",
            "\\\\server\\share\\app", "bin//app", "bin/app/", "app:stream", "dir/app ", "dir/CON.txt", "a/LPT¹.exe",
            ".SimpleAppHub-work/app", "a/.simpleapphub-install.json", "bin/\tapp" })
            invalid.Add(""" "packageTargets":{"lin":{"arm":{"url":"A.zip","launch": """ + JsonSerializer.Serialize(launch) + "}}}");
        foreach (var fields in invalid)
        {
            var catalog = Catalog(Release("1", fields));
            using var validJson = JsonDocument.Parse(catalog); // Each case must fail validation, not JSON syntax.
            using var client = Client(_ => Json(catalog));
            // These deliberately malformed Linux/macOS records must fail even on a Windows host.
            await RejectAsync(() => new CodeReposSource(client, Feed, Windows).GetCatalogAsync(), fields);
        }

        var path = Path.Combine(directory, "escape.json");
        using var offline = OfflineClient();
        foreach (var url in new[] { "../outside.zip", "%2e%2e/outside.zip" })
        {
            File.WriteAllText(path, Catalog(Release("1", """ "packageTargets":{"lin":{"arm": """ + JsonSerializer.Serialize(url) + "}}")));
            await RejectAsync(() => new CodeReposSource(offline, new Uri(path), Windows).GetCatalogAsync(), url);
        }
    }

    private static async Task CacheReplacementAsync(string directory)
    {
        const string valid = """ "packages":["winX-x64.zip","linuxX-x64.zip","macX-x64.zip"],"packageTargets":{} """;
        const string bad = """ "packages":[],"packageTargets":{"mac":{"x64":{"url":"A.zip","launch":"../app"}}} """;
        var fields = valid;
        var policy = "max-age=3600";
        var requests = 0;
        using var client = Client(_ =>
        {
            ++requests;
            var response = Json(Catalog(Release(fields == valid ? "good" : "bad", fields)));
            response.Headers.CacheControl = CacheControlHeaderValue.Parse(policy);
            return response;
        });
        CodeReposSource Source() => new(client, Feed, Path.Combine(directory, "mapped-cache"));
        var source = Source();
        var app = (await source.GetCatalogAsync()).Single();
        fields = bad;
        foreach (var directive in new[] { "max-age=3600", "no-store" })
        {
            policy = directive;
            await RejectAsync(() => source.RefreshCatalogAsync(), "malformed cache replacement");
            Check((await source.GetVersionsAsync(app)).Single().Version == "good", "Invalid refresh destroyed the in-memory snapshot.");
            int before = requests;
            var reopened = Source();
            if (directive == "no-store")
            {
                await RejectAsync(() => reopened.GetCatalogAsync(), "no-store must retire the previous disk entry");
                Check(requests == before + 1, "Reopened source reused a retired disk entry.");
            }
            else
            {
                var reopenedApp = (await reopened.GetCatalogAsync()).Single();
                Check(requests == before && (await reopened.GetVersionsAsync(reopenedApp)).Single().Version == "good",
                    "Malformed cacheable refresh displaced the valid on-disk catalog.");
            }
        }
    }

    private static async Task ZipLifecycleAsync(HubFixture fixture)
    {
        var directory = fixture.DirectoryPath;
        var catalogPath = Path.Combine(directory, "mapped.json");
        var scriptedPath = Path.Combine(directory, "Original Name.zip");
        var portablePath = Path.Combine(directory, "Vendor.zip");
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "mac" : "lin";
        File.WriteAllText(catalogPath, Catalog(
            Release("2", $$""" "packageTargets":{"{{os}}":{"x64":{"url":"Vendor.zip","launch":"vendor/bin/app"} } } """),
            Release("1", $$""" "packages":[],"packageTargets":{"{{os}}":{"x64":"Original%20Name.zip"} } """)));
        var windows = OperatingSystem.IsWindows();
        (string Name, string Contents) Hook(string name, string command) => windows
            ? (name + ".bat", "@echo off\r\n" + command + "\r\n")
            : (name + ".sh", command + "\n");
        File.WriteAllBytes(scriptedPath, HubFixture.Zip(("dist/original/metadata.xml", HubFixture.Metadata),
            Hook("dist/original/install", "echo installed>readme.txt"), Hook("dist/original/repair", "echo repaired>readme.txt"),
            Hook("dist/original/uninstall", "echo removed>../uninstalled.txt")));
        byte[] Portable(string text) => HubFixture.Zip(("vendor/bin/app", text), ("vendor/metadata.xml", "not a manifest"),
            Hook("vendor/install", windows ? "exit /b 31" : "exit 31"), Hook("vendor/repair", windows ? "exit /b 31" : "exit 31"),
            Hook("vendor/uninstall", windows ? "exit /b 31" : "exit 31"));
        File.WriteAllBytes(portablePath, Portable("portable"));
        using var client = OfflineClient();
        var source = new CodeReposSource(client, new Uri(catalogPath));
        var app = (await source.GetCatalogAsync()).Single();
        var versions = await source.GetVersionsAsync(app);
        InstallRequest Request(string version)
        {
            var release = versions.Single(v => v.Version == version);
            return new(app, release, release.Packages.Single(), fixture.Root);
        }
        var installer = new AppInstaller();
        var scripted = await installer.InstallAsync(Request("1"), source);
        Check(scripted.LaunchFile == Path.Combine(fixture.Root, app.Name, "1", "readme.txt") &&
            File.ReadAllText(scripted.LaunchFile).Trim() == "installed", "Mapped metadata ZIP did not run its install hook at the payload root.");
        var portable = await installer.UpdateAsync(Request("2"), source);
        Check(portable.LaunchFile == Path.Combine(fixture.Root, app.Name, "2", "bin", "app") &&
            File.ReadAllText(portable.LaunchFile) == "portable", "Mapped portable ZIP did not retain bin/app and bypass metadata and hooks.");
        await installer.RepairAsync(Request("1"), source);
        File.WriteAllBytes(portablePath, Portable("fixed"));
        await installer.RepairAsync(Request("2"), source);
        Check(File.ReadAllText(scripted.LaunchFile).Trim() == "repaired" && File.ReadAllText(portable.LaunchFile) == "fixed",
            "Mapped repairs did not preserve each ZIP's hook behavior.");
        installer = new AppInstaller();
        var found = installer.ListInstalled(fixture.Root).OrderBy(a => a.Version).ToArray();
        Check(found.SequenceEqual([scripted, portable]), "Restart lost mapped versions.");
        await installer.UninstallAsync(found[0]);
        Check(File.Exists(Path.Combine(fixture.Root, app.Name, "uninstalled.txt")) && File.Exists(portable.LaunchFile),
            "Scripted removal skipped its hook or removed the portable version.");
        await installer.UninstallAsync(found[1]);
        Check(installer.ListInstalled(fixture.Root).Count == 0, "Mapped packages survived uninstall.");
    }

    private static string Catalog(params string[] versions) =>
        """{"apps":[{"id":"mapped","name":"Mapped","publisher":"p","category":"c","description":"d","repository":"https://repo.invalid/app","versions":[""" +
        string.Join(',', versions) + "]}]}";
    private static string Release(string version, string fields) =>
        "{\"version\":" + JsonSerializer.Serialize(version) + ",\"channel\":\"Release\"" + (fields.Length == 0 ? "" : "," + fields) + "}";
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static HttpClient OfflineClient() => Client(request => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}"));
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new Handler(respond));
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request));
    }

    private static async Task RejectAsync(Func<Task> action, string input)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"Invalid mapping was accepted: {input}");
    }
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
