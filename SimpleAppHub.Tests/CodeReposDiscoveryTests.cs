using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class CodeReposDiscoveryTests
{
    private static readonly Uri Feed = new("https://catalog.invalid/apps.json");
    private const string GitHub = "https://api.github.com/repos/example/editor/releases";
    private const string GitLab = "https://gitlab.com/api/v4/projects/example%2Fgroup%2Ftool/releases";
    private const string NextLink = GitHub + "?page=2&per_page=50";
    private static readonly PackageHost Windows = new("Windows", Architecture.X64, new Version(10, 0, 22621));
    private static readonly PackageHost Linux = new("Linux", Architecture.Arm64, new Version(6, 8));
    private const string Catalog = """
        {"apps":[
          {"id":"editor","name":"Editor","publisher":"Example","category":"Tools","description":"An editor",
           "repository":"https://github.com/example/editor","packageTargets":{
             "win":{"x64":{"asset":"Editor-{version}.zip","launch":"bin/editor.exe"},
                    "arm64":{"asset":"Editor-{tag}-arm64.zip","launch":"bin/editor.exe"},
                    "x86":{"asset":"Fixed.zip","launch":"bin/editor.exe"}},
             "linux":{"x64":{"asset":"Editor-linux.tar.gz","launch":"bin/editor"}}}},
          {"id":"tool","name":"Tool","publisher":"Example","category":"Tools","description":"",
           "repository":"https://gitlab.com/example/group/tool"},
          {"id":"explicit","name":"Explicit","publisher":"Example","category":"Tools","description":"",
           "repository":"https://github.com/example/other","versions":[
             {"version":"legacy","channel":"Alpha","packages":["old/winX-x64.zip","old/linuxX-arm64.zip"]}]},
          {"id":"empty","name":"Empty","publisher":"Example","category":"Tools","description":"",
           "repository":"https://github.com/example/empty","versions":[]}
        ]}
        """;

    public static async Task GitHubAsync()
    {
        using var sandbox = new HubFixture();
        using var http = new Transport();
        using var client = new HttpClient(http);
        var source = new CodeReposSource(client, Feed, Windows);
        var apps = await source.GetCatalogAsync();
        var app = apps.Single(a => a.Id == "editor");
        Check(app == new AppInfo("editor", "Editor", "Example", "Tools", "An editor", new Uri("https://github.com/example/editor")) &&
            apps.Count == 4, "The pointer catalog did not expose its app metadata.");
        var legacy = (await source.GetVersionsAsync(apps.Single(a => a.Id == "explicit"))).Single();
        var empty = await source.GetVersionsAsync(apps.Single(a => a.Id == "empty"));
        Check(legacy.Version == "legacy" && legacy.Channel == ReleaseChannel.Alpha &&
            legacy.Packages.Single().DownloadUri == new Uri(Feed, "old/winX-x64.zip") && empty.Count == 0 && http.OtherRequests == 0,
            "Loading pointers or selecting an explicit app (even versions: []) changed offline behavior.");

        var publishedUpdate = false;
        const string oldUrl = "https://downloads.invalid/assets/901?download=1";
        const string newUrl = "https://downloads.invalid/assets/957?download=1";
        http.Respond = (uri, _) =>
        {
            if (uri.AbsoluteUri == oldUrl || uri.AbsoluteUri == newUrl)
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(HubFixture.Zip(("bin/editor.exe",
                    uri.AbsoluteUri == oldUrl ? "old download" : "new download"))) };
            if (uri == new Uri(NextLink))
                return Page([
                    GhRelease("v1.0", "2024-01-02", [Asset("Editor-1.0.zip.sha256"), Asset("editor-1.0.zip")]),
                    GhRelease("vintage", "2024-01-01", [Asset("Editor-vintage.zip")])]);
            ExpectEndpoint(uri, GitHub, 1);
            List<object> rows = [
                GhRelease("v4.0", "2024-01-08", [Asset("Editor-4.0.zip")], draft: true),
                GhRelease("v3.0", "2024-01-07", [Asset("Editor-3.0.zip")], prerelease: true)];
            if (publishedUpdate) rows.Add(GhRelease("v2.1", "2024-01-06", [Asset("Editor-2.1.zip", newUrl)]));
            rows.Add(GhRelease("v2.0", "2024-01-05", [Asset("Editor-2.0.zip", oldUrl), Asset("Editor-v2.0-arm64.zip"),
                Asset("Fixed.zip"), Asset("Editor-linux.tar.gz"), Asset("random.zip")]));
            return Page(rows, "Link", $"<{GitHub}?page=1>; rel=\"first\", <{NextLink}>; rel=\"next\"");
        };
        var versions = await source.GetVersionsAsync(app);
        Check(!versions.Any(v => v.Version == "4.0") && versions.Single(v => v.Version == "3.0").Channel == ReleaseChannel.Beta,
            "GitHub draft or prerelease handling was incorrect.");
        Check(versions.Single(v => v.Version == "vintage").Packages.Single().FileName == "Editor-vintage.zip",
            "GitHub page two was lost or a nonnumeric tag lost its leading v.");
        Check(versions.Where(v => v.Version == "1.0").All(v => v.Packages.Count == 0),
            "A checksum or case-only near match was offered for an unpublished selector.");

        var stable = versions.Single(v => v.Version == "2.0");
        var native = stable.Packages.Single(p => p.UpdateKey == "windows-x64-zip");
        var arm = stable.Packages.Single(p => p.UpdateKey == "windows-arm64-zip");
        Check(stable.Channel == ReleaseChannel.Release && stable.Packages.Count == 3 &&
            native.FileName == "Editor-2.0.zip" && native.DownloadUri == new Uri(oldUrl) &&
            native.PortableLaunchPath == "bin/editor.exe" && native.PlatformWarning is null &&
            arm.FileName == "Editor-v2.0-arm64.zip" && !string.IsNullOrWhiteSpace(arm.PlatformWarning) &&
            stable.Packages.Single(p => p.UpdateKey == "windows-x86-zip").FileName == "Fixed.zip",
            "Mapped GitHub offers lost published names, URLs, launch paths, OS filtering or architecture identity.");

        var linuxSource = new CodeReposSource(client, Feed, Linux);
        var tar = (await linuxSource.GetVersionsAsync(app)).Single(v => v.Version == "2.0").Packages.Single();
        Check(tar.FileName == "Editor-linux.tar.gz" && tar.ArchiveFormat == PortableArchiveFormat.TarGz &&
            tar.UpdateKey == "linux-x64-targz" && tar.PortableLaunchPath == "bin/editor" && !string.IsNullOrWhiteSpace(tar.PlatformWarning),
            "The discovered Linux portable target lost its archive format, declared launcher or x64 identity.");

        var installer = sandbox.NewInstaller();
        var request = new InstallRequest(app, stable, native, sandbox.Root) { CatalogKey = Feed.AbsoluteUri, TrackLatest = true };
        var installed = await installer.InstallAsync(request, source);
        Check(File.ReadAllText(installed.LaunchFile) == "old download", "Install did not open the published download URL.");

        publishedUpdate = true; // The catalog response remains byte-for-byte identical.
        var refreshed = (await source.RefreshCatalogAsync()).Single(a => a.Id == app.Id);
        var latest = LatestPackages.Newest(installed, await source.GetVersionsAsync(refreshed)) ??
            throw new InvalidOperationException("The tracked slot did not discover the newly published release.");
        Check(latest.Version.Version == "2.1" && latest.Package.DownloadUri == new Uri(newUrl) &&
            latest.Package.UpdateKey == native.UpdateKey && latest.Package.FileName == "Editor-2.1.zip",
            "Refresh did not resolve the renamed asset for the tracked target.");
        await installer.UpdateAsync(request with { App = refreshed, Version = latest.Version, Package = latest.Package }, source);
        var updated = sandbox.NewInstaller().ListInstalled(sandbox.Root).Single();
        Check(updated.Version == "2.1" && updated.LaunchFile == installed.LaunchFile && File.ReadAllText(updated.LaunchFile) == "new download",
            "Refreshing an unchanged pointer catalog did not update the existing tracked installation.");
    }

    public static async Task GitLabAsync()
    {
        const string download = "https://mirror.invalid/objects/876?attachment=1";
        const string direct = "https://gitlab.com/example/group/tool/-/releases/v1.0/downloads/linuxX-arm64.zip";
        using var http = new Transport();
        using var client = new HttpClient(http);
        var source = new CodeReposSource(client, Feed, Linux);
        var app = (await source.GetCatalogAsync()).Single(a => a.Id == "tool");
        http.Respond = (uri, _) =>
        {
            if (uri.AbsoluteUri == download)
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            if (PageNumber(uri) == 2)
            {
                ExpectEndpoint(uri, GitLab, 2);
                return Page([GlRelease("v1.0", "2024-01-01",
                    [new { name = "Previous Linux build", url = "https://mirror.invalid/old", direct_asset_url = direct }])]);
            }
            ExpectEndpoint(uri, GitLab, 1);
            return Page([GlRelease("v4.0", "2024-01-04", [Link("linuxX-arm64.zip", download)], upcoming: true),
                GlRelease("v3.0-beta.1", "2024-01-03", [Link("linuxX-arm64.zip", download)]),
                GlRelease("v2.0", "2024-01-02", [Link("linuxX-arm64.zip", download),
                Link("linuxX-x64.zip", "https://mirror.invalid/other.zip"), Link("winX-x64.zip", "https://mirror.invalid/win.zip")])],
                "X-Next-Page", "2");
        };
        var versions = await source.GetVersionsAsync(app);
        Check(versions.Select(v => (v.Version, v.Channel)).SequenceEqual([
            ("3.0-beta.1", ReleaseChannel.Beta), ("2.0", ReleaseChannel.Release), ("1.0", ReleaseChannel.Release)]),
            "GitLab release channels, upcoming release filtering or pagination changed.");
        var native = versions[1].Packages.Single(p => p.FileName == "linuxX-arm64.zip");
        var other = versions[1].Packages.Single(p => p.FileName == "linuxX-x64.zip");
        var previous = versions[2].Packages.Single();
        Check(versions[1].Packages.Count == 2 && native.DownloadUri == new Uri(download) && native.PlatformWarning is null &&
            native.PortableLaunchPath is null && native.UpdateKey == "linux-arm64-zip" &&
            previous.UpdateKey == native.UpdateKey && previous.DownloadUri == new Uri(direct) &&
            previous.FileName == native.FileName && !string.IsNullOrWhiteSpace(other.PlatformWarning),
            "GitLab offered a source archive/foreign OS or lost an asset name, download URL, warning or update key.");
        using var stream = await source.OpenPackageAsync(native);
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        Check(bytes.ToArray().SequenceEqual(new byte[] { 1, 2, 3 }), "GitLab opened the wrong published package.");
    }

    public static async Task FailuresAsync()
    {
        using var http = new Transport();
        using var client = new HttpClient(http);
        var source = new CodeReposSource(client, Feed, Windows);
        var apps = await source.GetCatalogAsync();
        var app = apps.Single(a => a.Id == "editor");
        await Throws<OperationCanceledException>(() => source.GetVersionsAsync(app, new CancellationToken(true)));
        Check(http.OtherRequests == 0, "A pre-cancelled discovery request contacted a repository.");

        // Cancel or fail on page two: page one alone must never become a successful snapshot.
        using var cancel = new CancellationTokenSource();
        var failure = "cancel";
        http.Respond = (uri, token) =>
        {
            if (uri != new Uri(NextLink))
            {
                ExpectEndpoint(uri, GitHub, 1);
                return Page([GhRelease("v2", "2024-01-02", [Asset("Editor-2.zip")])], "Link", $"<{NextLink}>; rel=\"next\"");
            }
            switch (failure)
            {
                case "cancel":
                    cancel.Cancel();
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Caller cancellation did not reach the paginated request.");
                case "error": return new(HttpStatusCode.ServiceUnavailable);
                default: return Page([GhRelease("v1", "2024-01-01", [Asset("Editor-1.zip")])]);
            }
        };
        await Throws<OperationCanceledException>(() => source.GetVersionsAsync(app, cancel.Token));
        failure = "error";
        await Throws<HttpRequestException>(() => source.GetVersionsAsync(app));
        var legacy = apps.Single(a => a.Id == "explicit");
        Check((await source.GetVersionsAsync(legacy)).Single().Version == "legacy", "A repository outage hid explicit releases.");
        failure = "recovered";
        Check((await source.GetVersionsAsync(app)).Select(v => v.Version).SequenceEqual(["2", "1"]),
            "A failed paginated lookup could not be retried on the same catalog.");
    }

    public static async Task PointerRulesAsync()
    {
        using var http = new Transport { CatalogJson = """{"apps":[{"repository":"https://github.com/example/editor/releases"}]}""" };
        using var client = new HttpClient(http);
        IAppSourcePlugin source = new CodeReposSource(client, Feed, Windows);
        var app = (await source.GetCatalogAsync()).Single();
        Check(app.Id == "github.com/example/editor" && app.Name == "editor" && app.Publisher == "example" && http.OtherRequests == 0,
            "A repository URL alone should identify and display the app without network discovery.");
        http.Respond = (uri, _) =>
        {
            ExpectEndpoint(uri, GitHub, 1);
            return Page([GhRelease($"v{http.OtherRequests}", "2024-01-02", [Asset("win11-x64.zip")])],
                "Cache-Control", http.OtherRequests == 1 ? "max-age=300" : "no-store");
        };
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Release)).Single().Version == "1" &&
            (await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0 && http.OtherRequests == 1,
            "Switching channels should reuse a fresh release list.");
        await source.RefreshCatalogAsync();
        Check((await source.GetVersionsAsync(app)).Single().Version == "2" &&
            (await source.GetVersionsAsync(app)).Single().Version == "3",
            "An unchanged pointer catalog suppressed refresh or a no-store response was reused.");

        foreach (var entry in new[]
        {
            """{"repository":"https://example.invalid/owner/editor"}""",
            """{"repository":"https://github.com/owner/editor","packageTargets":{"win":{"x64":{"url":"fixed.zip"}}}}""",
            """{"repository":"https://gitlab.com/group/editor","packageTargets":{"lin":{"arm":{"asset":"{unknown}.tar.gz"}}}}""",
            """{"repository":"https://github.com/owner/editor","packageTargets":{"win":{"x64":{"asset":"app.zip","launch":"../app.exe"}}}}"""
        })
        {
            http.CatalogJson = "{\"apps\":[" + entry + "]}";
            await Throws<InvalidDataException>(() => source.RefreshCatalogAsync());
        }
        Check(http.OtherRequests == 3, "An invalid pointer made a repository request.");
    }

    private static object Asset(string name, string? url = null) =>
        new { name, browser_download_url = url ?? $"https://downloads.invalid/{name}", state = "uploaded" };

    private static object GhRelease(string tag, string day, object[] assets, bool prerelease = false, bool draft = false) =>
        new { tag_name = tag, name = "Release " + tag, created_at = day + "T12:00:00Z", published_at = day + "T12:00:00Z", draft, prerelease, assets };

    private static object Link(string name, string url) => new { name, url, link_type = "package" };

    private static object GlRelease(string tag, string day, object[] links, bool upcoming = false) => new
    {
        tag_name = tag, name = "Release " + tag, released_at = day + "T12:00:00Z", upcoming_release = upcoming,
        assets = new { links, sources = new[] { new { format = "zip", url = "https://gitlab.com/archive/linuxX-x86.zip" } } }
    };

    private static HttpResponseMessage Page(IEnumerable<object> rows, string? header = null, string? value = null)
    {
        var response = Json(JsonSerializer.Serialize(rows));
        if (header != null) response.Headers.Add(header, value);
        return response;
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static int PageNumber(Uri uri) => int.Parse(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"] ?? "1");
    private static void ExpectEndpoint(Uri uri, string endpoint, int page) =>
        Check(uri.GetLeftPart(UriPartial.Path).Equals(endpoint, StringComparison.OrdinalIgnoreCase) && PageNumber(uri) == page,
            $"Expected release list {endpoint}, page {page}; got {uri}.");

    private sealed class Transport : HttpMessageHandler
    {
        public string CatalogJson { get; set; } = Catalog;
        public int OtherRequests { get; private set; }
        public Func<Uri, CancellationToken, HttpResponseMessage> Respond { get; set; } =
            (uri, _) => throw new InvalidOperationException($"Unexpected request before selecting a repository: {uri}");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.Method == HttpMethod.Get, $"Unexpected method: {request.Method}");
            var uri = request.RequestUri!;
            if (uri != Feed) Check(++OtherRequests <= 25, $"Unbounded fixture request loop: {uri}");
            var response = uri == Feed ? Json(CatalogJson) : Respond(uri, token);
            response.RequestMessage = request;
            return Task.FromResult(response);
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
