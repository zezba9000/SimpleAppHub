using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.Blender;

namespace SimpleAppHub.Tests;

internal static class BlenderSourceTests
{
    private const string Root = "https://download.blender.org/release/";
    private const string WindowsStem = "blender-5.3.1-windows-x64";
    private const string DailyFeed = "https://builder.blender.org/download/daily/?format=json&v=1";
    private const string ArchiveFeed = "https://builder.blender.org/download/daily/archive/?format=json&v=1";
    private const string DailyRoot = "https://cdn.builder.blender.org/download/daily/";
    private const string NewHash = "0abc00000002", OldHash = "fabc00000001";
    private const string NewBeta = "5.3.1-beta+v53." + NewHash, OldBeta = "5.3.1-beta+v53." + OldHash;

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

        var snapshots = await Task.WhenAll(source.GetVersionsAsync(app, ReleaseChannel.Release),
            source.GetVersionsAsync(app, ReleaseChannel.Release));
        Check(server.Requests == 7, "Expected one root index and the six newest series, even with concurrent callers.");
        var releases = snapshots[0];
        Check(releases.Select(v => v.Version).SequenceEqual(["5.3.1", "4.5.10", "4.5.9"]) &&
            releases.All(v => v.Channel == ReleaseChannel.Release), "Expected distinct stable versions in numeric order.");
        var packages = releases[0].Packages;
        Check(packages.Count == 2 && packages[0].FileName == WindowsStem + ".zip" &&
            packages[0].PlatformWarning is null && packages[1].FileName.EndsWith("-arm64.zip") &&
            !string.IsNullOrEmpty(packages[1].PlatformWarning), "Offer both Windows ZIPs with the native architecture first.");
        var zip = packages[0];
        Check(packages.Select(p => p.UpdateKey).SequenceEqual(["windows-x64-zip", "windows-arm64-zip"]) &&
            releases.Skip(1).All(v => v.Packages.Single().UpdateKey == zip.UpdateKey),
            "Windows release keys must distinguish architectures and survive versioned filenames.");
        Check(zip.PortableLaunchPath == WindowsStem + "/blender.exe" && zip.ArchiveFormat == PortableArchiveFormat.Zip &&
            zip.DownloadUri == new Uri(Root + "Blender5.3/" + WindowsStem + ".zip"), "Wrong upstream Windows layout.");

        await Throws<InvalidDataException>(() => source.OpenPackageAsync(zip with { DownloadUri = new Uri("https://other.invalid/file") }));
        Check(server.Requests == 7, "An unofficial download URL was requested.");
        var temp = Directory.CreateTempSubdirectory("SimpleAppHub-blender-").FullName;
        try
        {
            var installer = TestHost.Installer(temp);
            var installed = await installer.InstallAsync(new InstallRequest(app, releases[0], zip, temp), source);
            Check(installed.LaunchFile == Path.Combine(temp, app.Name, releases[0].Version, "blender.exe") &&
                File.ReadAllText(installed.LaunchFile) == "fixture" &&
                installer.ListInstalled(temp).Single().LaunchFile == installed.LaunchFile,
                "The hub could not install and rediscover the upstream ZIP without metadata.xml.");
            await installer.UninstallAsync(installed);
        }
        finally { Directory.Delete(temp, true); }

        server.Offline = true;
        await Throws<HttpRequestException>(() => source.RefreshCatalogAsync());
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Release)).First().Version == "5.3.1", "A failed refresh discarded the good snapshot.");
        server.Offline = false;
        server.AddPatch = true;
        await source.RefreshCatalogAsync();
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Release)).First().Version == "5.3.2", "Explicit refresh didn't replace the cached versions.");

        var linux = new BlenderSource(client, "linux", Architecture.Arm64);
        server.Offline = true;
        await Throws<HttpRequestException>(() => linux.GetVersionsAsync(app, ReleaseChannel.Release));
        server.Offline = false;
        var linuxVersions = await linux.GetVersionsAsync(app, ReleaseChannel.Release);
        var tar = linuxVersions.First().Packages.Single();
        Check(linuxVersions.All(v => v.Packages.Single().UpdateKey == "linux-x64-tarxz"),
            "Linux release keys must use the archive architecture even on an ARM64 host.");
        Check(linuxVersions.Select(v => v.Version).SequenceEqual(["5.3.1", "4.5.10", "4.5.9"]) &&
            tar.ArchiveFormat == PortableArchiveFormat.TarXz && tar.FileName == "blender-5.3.1-linux-x64.tar.xz" &&
            tar.PortableLaunchPath == "blender-5.3.1-linux-x64/blender" && !string.IsNullOrEmpty(tar.PlatformWarning),
            "Linux should retry after failure and only expose upstream Linux tar.xz files.");

        var count = server.Requests;
        var mac = new BlenderSource(client, null, Architecture.Arm64);
        Check((await mac.GetVersionsAsync(app)).Count == 0 && server.Requests == count, "Do not offer unsupported macOS DMGs.");
        Check(server.DailyRequests == 0, "Catalog, Release, refresh and unsupported platforms must not fetch daily builds.");
        await BetaAsync(app);
    }

    private static async Task BetaAsync(AppInfo app)
    {
        using var server = new ReleaseIndex { DailyJson = BetaFixture(), ArchiveJson = BetaFixture(archive: true), Offline = true };
        using var client = new HttpClient(server);
        IAppSourcePlugin source = new BlenderSource(client, "windows", Architecture.Arm64);
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Alpha)).Count == 0 && server.DailyRequests == 0,
            "Alpha is not a supported Blender channel.");
        var snapshots = await Task.WhenAll(source.GetVersionsAsync(app, ReleaseChannel.Beta),
            source.GetVersionsAsync(app, ReleaseChannel.Beta));
        var betas = snapshots[0];
        Check(server.Requests == 0 && server.DailyRequests == 1 && server.ArchiveRequests == 1, "Selecting Beta should share one request per beta index and not load stable.");
        Check(betas.Select(v => v.Version).SequenceEqual([NewBeta, OldBeta]) && betas.All(v => v.Channel == ReleaseChannel.Beta),
            "Only explicit vanilla Betas should be offered, with newer builds first and distinct install identities.");
        var arm = betas[0].Packages[0];
        var amd = betas[0].Packages[1];
        Check(arm.UpdateKey == "windows-arm64-zip" && amd.UpdateKey == "windows-x64-zip" &&
            betas[1].Packages.Single().UpdateKey == amd.UpdateKey,
            "Beta keys must normalize upstream architecture aliases and ignore daily build hashes.");
        const string armStem = "blender-" + NewBeta + "-windows.arm64-release";
        Check(betas[0].Packages.Count == 2 && arm.FileName == armStem + ".zip" && arm.DownloadUri.OriginalString == DailyRoot + arm.FileName &&
            arm.ArchiveFormat == PortableArchiveFormat.Zip && arm.PortableLaunchPath == armStem + "/blender.exe" && arm.PlatformWarning is null &&
            amd.FileName.EndsWith("-windows.amd64-release.zip") && !string.IsNullOrEmpty(amd.PlatformWarning),
            "Daily ZIPs must use upstream layout and prefer the native Windows architecture.");

        var linux = new BlenderSource(client, "linux", Architecture.X64);
        var linuxVersions = await linux.GetVersionsAsync(app, ReleaseChannel.Beta);
        var linuxBeta = linuxVersions[0];
        const string linuxStem = "blender-" + NewBeta + "-linux.x86_64-release";
        var tar = linuxBeta.Packages.Single();
        Check(linuxVersions.All(v => v.Packages.Single().UpdateKey == "linux-x64-tarxz"),
            "Archived and current Linux Beta filenames must identify the same x64 target.");
        Check(linuxBeta.Version == NewBeta && tar.DownloadUri.OriginalString == DailyRoot + linuxStem + ".tar.xz" &&
            tar.ArchiveFormat == PortableArchiveFormat.TarXz && tar.PortableLaunchPath == linuxStem + "/blender" && tar.PlatformWarning is null,
            "Daily Linux tar.xz uses the full dotted upstream stem and Blender launcher.");
        const string actualLinuxStem = "blender-5.3.0-beta+v53.7e7c173d45c8-linux.x86_64-release";
        Check(linuxVersions.Count == 2 && linuxVersions[1].Version == "5.3.0-beta+v53.7e7c173d45c8" &&
            linuxVersions[1].Packages.Single().DownloadUri.OriginalString == DailyRoot + "archive/" + actualLinuxStem + ".tar.xz" &&
            linuxVersions[1].Packages.Single().PortableLaunchPath == actualLinuxStem + "/blender",
            "The recorded upstream Linux Beta entry must retain the launch path confirmed in its tar header.");
        await Throws<InvalidDataException>(() => source.OpenPackageAsync(tar));
        await Throws<InvalidDataException>(() => source.OpenPackageAsync(arm with { DownloadUri = new Uri(arm.DownloadUri + "#unexpected") }));
        await Throws<InvalidDataException>(() => source.OpenPackageAsync(arm with { PortableLaunchPath = null }));
        Check(server.BetaDownloads == 0, "A foreign or altered package was downloaded.");

        Check((await source.GetVersionsAsync(app)).SequenceEqual(betas), "Legacy discovery lost Betas during stable service outage.");
        server.Offline = false;
        var all = await source.GetVersionsAsync(app);
        Check(all.Select(v => v.Version).SequenceEqual(["5.3.1", NewBeta, OldBeta, "4.5.10", "4.5.9"]),
            "Legacy discovery must include both channels, newest versions first.");
        var stable = all.First(v => v.Channel == ReleaseChannel.Release);
        var root = Directory.CreateTempSubdirectory("SimpleAppHub-blender-beta-");
        try
        {
            var installer = TestHost.Installer(root.FullName);
            var selected = new[] { stable, betas[1], betas[0] };
            foreach (var v in selected)
                await installer.InstallAsync(new InstallRequest(app, v, v.Packages[0], root.FullName)
                    { CatalogKey = "plugin:blender" }, source);
            var installed = TestHost.Installer(root.FullName).ListInstalled(root.FullName);
            Check(installed.Count == selected.Length && selected.All(v => installed.Any(i =>
                i.Version == v.Version && i.CatalogKey == "plugin:blender" && i.LaunchFile ==
                Path.Combine(root.FullName, app.Name, v.Version, "blender.exe") &&
                File.Exists(i.LaunchFile))), "Stable and both Beta builds must be rediscovered separately using installation metadata.");
            await installer.UninstallAsync(installed.Single(i => i.Version == NewBeta));
            Check(installer.ListInstalled(root.FullName).Count == 2, "Uninstalling a Beta removed a sibling installation.");
        }
        finally { root.Delete(true); }

        server.DailyOffline = true;
        await source.RefreshCatalogAsync();
        var archived = (await source.GetVersionsAsync(app, ReleaseChannel.Beta)).First().Packages[0];
        Check(archived.DownloadUri.OriginalString == DailyRoot + "archive/" + arm.FileName, "An active-feed outage hid the archived betas.");
        using (var stream = await source.OpenPackageAsync(archived)) Check(stream.ReadByte() == 'P', "Could not open archived beta ZIP.");
        server.ArchiveJson = "[]";
        server.DailyOffline = false;
        server.DailyJson = "[]";
        await source.RefreshCatalogAsync();
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0, "Empty active and archive feeds should show no betas.");
        server.DailyOffline = true;
        var requests = server.DailyRequests;
        await source.RefreshCatalogAsync();
        Check(server.DailyRequests == requests, "Refreshing stable contacted the daily service.");
        await Throws<HttpRequestException>(() => source.GetVersionsAsync(app, ReleaseChannel.Beta));
        Check((await source.GetVersionsAsync(app)).All(v => v.Channel == ReleaseChannel.Release), "Daily outage blocked legacy stable discovery.");
        server.DailyOffline = false;
        server.DailyJson = "not json";
        Check((await source.GetVersionsAsync(app)).First().Version == stable.Version, "Malformed daily JSON blocked stable discovery.");

        server.DailyJson = "[]";
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0, "A healthy empty daily feed is not an error.");
        requests = server.BetaDownloads;
        await Throws<InvalidDataException>(() => source.OpenPackageAsync(arm));
        Check(server.BetaDownloads == requests, "A refreshed-away daily build was downloaded.");
        server.DailyJson = BetaFixture();
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0, "Empty daily snapshot was not cached.");
        await source.RefreshCatalogAsync();
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 2, "Refresh did not invalidate an empty snapshot.");
        server.BetaGone = true;
        await Throws<HttpRequestException>(() => source.OpenPackageAsync(arm));
        server.DailyJson = "[]";
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0, "A rotated-out download left a stale daily offer.");

        // A slow daily response captured before a reload must not block stable callers or
        // replace a fresh empty snapshot with obsolete offers when it finally arrives.
        await source.RefreshCatalogAsync();
        server.DailyJson = BetaFixture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.DailyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldDaily = gate.Task;
        var pending = source.GetVersionsAsync(app, ReleaseChannel.Beta);
        try
        {
            await server.DailyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            server.HoldDaily = null;
            server.DailyJson = "[]";
            await source.RefreshCatalogAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0, "New snapshot reused an in-flight response.");
        }
        finally { gate.TrySetResult(); }
        Check((await pending).Count == 0, "A slow fetch returned obsolete daily offers after refresh.");

        await source.RefreshCatalogAsync();
        using var cancel = new CancellationTokenSource();
        server.DailyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HoldDaily = new TaskCompletionSource().Task;
        var cancelled = source.GetVersionsAsync(app, cancel.Token);
        await server.DailyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Throws<OperationCanceledException>(() => cancelled);
    }

    // Schema and naming from the official v1 array, using synthetic Beta hashes (the live
    // feed need not have an active Beta). In particular Linux's file_extension really is "xz".
    private static string BetaFixture(bool archive = false)
    {
        var root = archive ? DailyRoot + "archive/" : DailyRoot;
        JsonObject Build(string hash = "badd00000001", string os = "windows", string arch = "amd64",
            string cycle = "beta", string branch = "v53", string? extension = null, long time = 1796871951)
        {
            extension ??= os == "linux" ? "tar.xz" : "zip";
            var name = $"blender-5.3.1-{cycle}+{branch}.{hash}-{os}.{arch}-release.{extension}";
            return new()
            {
                ["url"] = root + name, ["app"] = "Blender", ["version"] = "5.3.1", ["risk_id"] = cycle,
                ["branch"] = branch, ["patch"] = "", ["hash"] = hash, ["platform"] = os, ["architecture"] = arch,
                ["bitness"] = 64, ["file_mtime"] = time, ["file_name"] = name, ["file_size"] = 425840526,
                ["file_extension"] = extension.Split('.')[^1], ["release_cycle"] = cycle
            };
        }

        var rows = new JsonArray(Build(OldHash, time: 1796771951), Build(NewHash, arch: "arm64"), Build(NewHash),
            Build(NewHash), Build(NewHash, "linux", "x86_64"), Build(os: "darwin", arch: "arm64", extension: "dmg"),
            Build(cycle: "alpha", branch: "main"), Build(cycle: "candidate"), Build(cycle: "stable"),
            Build(branch: "experimental"), Build(branch: "v52"), Build(extension: "msi"), Build(extension: "msix"),
            Build(extension: "zip.sha256"), Build(os: "linux", arch: "x86_64", extension: "tar.gz"),
            Build(os: "source", extension: "tar.xz"), Build(hash: "../bad"), null, "malformed");
        foreach (var (key, value) in new (string, string)[]
        {
            ("app", "Blender Benchmark"), ("patch", "123"), ("risk_id", "stable"), ("release_cycle", "alpha"),
            ("version", "5.3.2"), ("file_name", "renamed.zip"), ("url", "https://other.invalid/file.zip"),
            ("url", DailyRoot + Build()["file_name"] + "?different"), ("file_extension", "msi"), ("file_mtime", "yesterday")
        })
        {
            var row = Build();
            row[key] = value;
            rows.Add(row);
        }
        // A genuine archived entry (not a synthetic Alpha renamed to Beta). The first
        // regular file in this published tar.xz was <full archive stem>/blender.
        if (archive) rows.Add(JsonNode.Parse("""
            {
                "url":"https://cdn.builder.blender.org/download/daily/archive/blender-5.3.0-beta+v53.7e7c173d45c8-linux.x86_64-release.tar.xz",
                "app":"Blender","version":"5.3.0","risk_id":"beta","branch":"v53","patch":"",
                "hash":"7e7c173d45c8","platform":"linux","architecture":"x86_64","bitness":64,
                "file_mtime":1793756754,"file_name":"blender-5.3.0-beta+v53.7e7c173d45c8-linux.x86_64-release.tar.xz",
                "file_size":400989004,"file_extension":"xz","release_cycle":"beta"
            }
            """));
        return rows.ToJsonString();
    }

    // nginx's autoindex links are authoritative; text may be truncated for long filenames.
    private static string Index(params string[] names) => "<html><body><pre>" + string.Join('\n',
        names.Prepend("../").Select(name => $"<a href=\"{name}\">{name[..Math.Min(16, name.Length)]}</a>    08-Dec-2026 10:09   -")) +
        "</pre></body></html>";

    private sealed class ReleaseIndex : HttpMessageHandler
    {
        public int Requests, DailyRequests, ArchiveRequests, BetaDownloads;
        public bool Offline, AddPatch, DailyOffline, BetaGone;
        public string DailyJson = "[]";
        public TaskCompletionSource? DailyStarted;
        public Task? HoldDaily;
        public string ArchiveJson = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            if (url == ArchiveFeed)
            {
                Interlocked.Increment(ref ArchiveRequests);
                return new(HttpStatusCode.OK) { Content = new StringContent(ArchiveJson) };
            }
            if (url == DailyFeed)
            {
                Interlocked.Increment(ref DailyRequests);
                var json = DailyJson;
                if (HoldDaily is { } hold)
                {
                    DailyStarted!.TrySetResult();
                    await hold.WaitAsync(token);
                }
                return DailyOffline ? new(HttpStatusCode.ServiceUnavailable) : new(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
            if (url.StartsWith(DailyRoot, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref BetaDownloads);
                if (BetaGone) return new(HttpStatusCode.Gone);
                var name = url.Split('/')[^1];
                if (name == $"blender-{NewBeta}-windows.arm64-release.zip" || name == $"blender-{OldBeta}-windows.amd64-release.zip")
                    return ZipResponse(name[..^4]);
                throw new InvalidOperationException($"Unexpected Blender daily archive request: {url}");
            }
            Interlocked.Increment(ref Requests);
            if (Offline) return new(HttpStatusCode.ServiceUnavailable);
            if (url == Root + "Blender5.3/" + WindowsStem + ".zip" ||
                url == Root + "Blender5.3/blender-5.3.1-windows-arm64.zip")
                return ZipResponse(Path.GetFileNameWithoutExtension(url));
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

        private static HttpResponseMessage ZipResponse(string stem) => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(HubFixture.Zip((stem + "/blender.exe", "fixture")))
        };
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
