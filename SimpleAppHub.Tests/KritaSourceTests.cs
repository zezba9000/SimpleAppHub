using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.Krita;

namespace SimpleAppHub.Tests;

internal static class KritaSourceTests
{
    private const string Stable = "https://download.kde.org/stable/krita/";
    private const string Attic = "https://download.kde.org/Attic/krita/";
    private const string Beta = "https://download.kde.org/unstable/krita/";

    public static async Task RunAsync()
    {
        using var kde = new KdeIndex();
        using var http = new HttpClient(kde);
        var windows = new KritaSource(http, "windows", Architecture.X86);
        var app = (await windows.GetCatalogAsync()).Single();
        Check(app.Id == "krita" && windows.Id == "krita" && app.Name == windows.Name && windows.Settings.Count == 0,
            "Krita should be an offline catalog entry with an empty settings page.");
        await Throws<KeyNotFoundException>(() => windows.GetVersionsAsync(app with { Id = "missing" }));
        await Throws<OperationCanceledException>(() => windows.GetVersionsAsync(app, new CancellationToken(true)));
        var mac = new KritaSource(http, null, Architecture.Arm64);
        Check((await mac.GetVersionsAsync(app)).Count == 0 && (await mac.RefreshCatalogAsync()).Count == 1 &&
            (await windows.GetVersionsAsync(app, ReleaseChannel.Testing)).Count == 0 &&
            (await windows.GetVersionsAsync(app, ReleaseChannel.Alpha)).Count == 0 && kde.Requests.Count == 0,
            "Unsupported hosts/channels and catalog startup should make no HTTP requests.");

        var reads = await Task.WhenAll(windows.GetVersionsAsync(app, ReleaseChannel.Release),
            windows.GetVersionsAsync(app, ReleaseChannel.Release));
        var releases = reads[0];
        Check(kde.Requests.Count == 14 && kde.Requests.Values.All(n => n == 1) && !kde.Requests.ContainsKey(Beta),
            "Release should share concurrent reads and inspect only bounded current and historical directories.");
        Check(releases.Select(v => v.Version).SequenceEqual(
            ["6.0.5", "6.0.4.1", "5.3.5", "5.3.4.1", "5.3.4", "5.3.3", "5.2.16", "5.2.10", "5.1.5", "4.4.3"]) &&
            releases.All(v => v.Channel == ReleaseChannel.Release), "Incorrect stable filtering or numeric version/series ordering.");
        var zip = releases[0].Packages.Single();
        Check(zip.DownloadUri.OriginalString == Stable + "6.0.5/krita-x64-6.0.5.zip" &&
            zip.ArchiveFormat == PortableArchiveFormat.Zip && zip.PortableLaunchPath == "krita-x64-6.0.5/bin/krita.exe" &&
            zip.PlatformWarning?.Contains("X64") == true, "Wrong URL, launch target or architecture for the current portable ZIP.");
        var old = releases[^1].Packages;
        Check(zip.UpdateKey == "windows-x64-zip" && old.Select(p => p.UpdateKey).SequenceEqual(["windows-x86-zip", zip.UpdateKey]),
            "Current and historical Windows ZIPs must keep the same keys per published architecture.");
        Check(old.Count == 2 && old[0].PlatformWarning is null && old[0].FileName == "krita-x86-4.4.3.zip" &&
            old[0].PortableLaunchPath == "krita-x86-4.4.3/bin/krita.exe" && old[1].PlatformWarning is not null,
            "Both published architectures of the last Windows 32-bit release should be visible, native first.");
        using (var stream = await windows.OpenPackageAsync(zip))
        using (var archive = new ZipArchive(stream))
            Check(archive.GetEntry(zip.PortableLaunchPath!) != null, "ZIP launcher did not resolve in the recorded layout.");
        var root = Directory.CreateTempSubdirectory("SimpleAppHub-krita-");
        try
        {
            var installer = TestHost.Installer(root.FullName);
            var installed = await installer.InstallAsync(new InstallRequest(app, releases[0], zip, root.FullName), windows);
            var dir = Path.Combine(root.FullName, app.Name, releases[0].Version);
            Check(installed.LaunchFile == Path.Combine(dir, "bin", "krita.exe") && File.ReadAllText(installed.LaunchFile) == "fixture" &&
                File.ReadAllText(Path.Combine(dir, "share", "krita", "brush")) == "brush" && TestHost.Installer(root.FullName).ListInstalled(root.FullName).Single() == installed,
                "Only the common Krita wrapper should be removed; bin and share must remain siblings.");
            await installer.UninstallAsync(installed);
        }
        finally { root.Delete(true); }
        var count = kde.Requests.Values.Sum();
        foreach (var invalid in new[]
        {
            zip with { DownloadUri = new Uri(zip.DownloadUri + "?mirror=elsewhere") },
            zip with { DownloadUri = new Uri(zip.DownloadUri + "#unexpected") },
            zip with { DownloadUri = new Uri("https://unofficial.invalid/" + zip.FileName) },
            zip with { DownloadUri = new Uri(Stable + "5.3.5/" + zip.FileName) },
            zip with { FileName = "../" + zip.FileName }, zip with { PortableLaunchPath = null }
        }) await Throws<InvalidDataException>(() => windows.OpenPackageAsync(invalid));
        Check(kde.Requests.Values.Sum() == count, "Invalid requests reached the transport.");

        var linux = new KritaSource(http, "linux", Architecture.Arm64);
        var images = await linux.GetVersionsAsync(app, ReleaseChannel.Release);
        Check(images.Count == releases.Count - 1 && images.All(v => v.Packages.Count == 1),
            "Linux should only see published AppImages; the extra Windows archive should not be fetched.");
        foreach (var version in images)
        {
            var p = version.Packages.Single();
            var name = $"krita-{version.Version}-x86_64." + (version.Version == "5.1.5" ? "appimage" : "AppImage");
            Check(p.UpdateKey == "linux-x64-appimage", "AppImage keys must survive version and extension case changes.");
            Check(p.FileName == name && p.PortableLaunchPath == name && p.ArchiveFormat == PortableArchiveFormat.AppImage &&
                p.DownloadUri.OriginalString.EndsWith("/" + version.Version + "/" + name, StringComparison.Ordinal) &&
                p.PlatformWarning?.Contains("X64") == true, "Linux must launch the actual upstream filename, including case.");
        }
        await Throws<InvalidDataException>(() => linux.OpenPackageAsync(zip));
        using (var stream = await linux.OpenPackageAsync(images[0].Packages.Single()))
            Check(stream.ReadByte() == 0x7f, "AppImage must be returned as the raw upstream binary stream.");

        // Channel discovery is independent; every Beta directory and artifact must explicitly agree.
        var betas = await Task.WhenAll(linux.GetVersionsAsync(app, ReleaseChannel.Beta), linux.GetVersionsAsync(app, ReleaseChannel.Beta));
        Check(kde.Requests[Beta] == 1 && betas[0].Select(v => v.Version).SequenceEqual(
            ["6.0.0-beta10", "6.0.0-beta3", "6.0.0-beta2", "5.3.0-beta3", "5.2.3-beta1"]) &&
            betas[0].All(v => v.Channel == ReleaseChannel.Beta && v.Packages.Count == 1),
            "Betas should share one fetch, exclude RC/alpha/stable, and compare the beta number numerically.");
        var legacyBeta = (await windows.GetVersionsAsync(app, ReleaseChannel.Beta))[^1].Packages.Single();
        Check(legacyBeta.UpdateKey == zip.UpdateKey && betas[0].All(v => v.Packages.Single().UpdateKey == "linux-x64-appimage"),
            "Beta builds, including the unlabelled Windows ZIP, must identify their actual target.");
        Check(legacyBeta.DownloadUri.OriginalString == Beta + "5.2.3-beta1/krita-5.2.3-beta1.zip" &&
            legacyBeta.PortableLaunchPath == "krita-5.2.3-beta1-3e827a72/bin/krita.exe" && legacyBeta.PlatformWarning?.Contains("X64") == true,
            "The unlabelled beta ZIP has a verified x64 launcher under a commit-suffixed directory.");
        var currentBeta = (await windows.GetVersionsAsync(app, ReleaseChannel.Beta))[1].Packages.Single();
        Check(currentBeta.PortableLaunchPath == "krita-x64-6.0.0-beta3/bin/krita.exe" &&
            currentBeta.DownloadUri.OriginalString == Beta + "6.0.0-beta3/krita-x64-6.0.0-beta3.zip",
            "Wrong Windows launcher for the genuine 6.0.0-beta3 ZIP.");
        var all = await windows.GetVersionsAsync(app);
        Check(all.Count == releases.Count + betas[0].Count && all[2].Version == "6.0.0-beta10" &&
            all[5].Version == "5.3.5", "Legacy discovery must combine both channels in numeric order.");
        await RefreshAndFailureAsync();
    }

    private static async Task RefreshAndFailureAsync()
    {
        using var kde = new KdeIndex();
        using var client = new HttpClient(kde);
        var source = new KritaSource(client, "windows", Architecture.X64);
        var app = (await source.GetCatalogAsync()).Single();
        kde.Fail(Attic);
        var current = await source.GetVersionsAsync(app, ReleaseChannel.Release);
        Check(current.Count == 3 && current[0].Packages.Single().PlatformWarning is null,
            "An unavailable Attic must not hide current native releases.");
        kde.Fail(Stable);
        kde.Restore(Attic);
        var recovered = await source.GetVersionsAsync(app, ReleaseChannel.Release);
        Check(recovered.Count == 10 && kde.Requests[Stable] == 1 && kde.Requests[Attic] == 2,
            "Failed historical discovery should retry; the good current snapshot should stay cached.");
        kde.Fail(Attic);
        await Throws<HttpRequestException>(() => source.RefreshCatalogAsync());
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Release)).Count == recovered.Count,
            "A failed refresh discarded the previous release snapshots.");
        kde.Fail(Beta);
        await Throws<HttpRequestException>(() => source.GetVersionsAsync(app, ReleaseChannel.Beta));
        Check((await source.GetVersionsAsync(app)).All(v => v.Channel == ReleaseChannel.Release),
            "An unavailable beta service blocked legacy release discovery.");
        kde.Restore(Beta);
        kde.List(Beta, "6.0.0-rc1/", "updates/");
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0, "RC is not Beta.");
        kde.List(Beta, "6.0.0-beta3/");
        var requests = kde.Requests[Beta];
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 0 && kde.Requests[Beta] == requests,
            "A healthy empty beta index wasn't cached.");
        kde.Restore(Stable);
        kde.Restore(Attic);
        kde.List(Stable, "6.0.10/");
        kde.Assets(Stable, "6.0.10");
        await source.RefreshCatalogAsync();
        Check(kde.Requests[Beta] == requests && (await source.GetVersionsAsync(app, ReleaseChannel.Release))[0].Version == "6.0.10" &&
            (await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Single().Version == "6.0.0-beta3",
            "Refresh should replace release snapshots and lazily invalidate even an empty Beta snapshot.");
        kde.List(Stable, "6.0.10/", "6.0.9/", "6.0.8/", "6.0.7/", "6.0.6/", "6.0.5/", "6.0.4/");
        foreach (var v in new[] { "6.0.9", "6.0.8", "6.0.7", "6.0.6" }) kde.Assets(Stable, v);
        await source.RefreshCatalogAsync(); // 6.0.4 has no route: the stable directory budget is six.
        kde.List(Beta, Enumerable.Range(1, 10).Select(n => $"6.0.0-beta{n}/").ToArray());
        foreach (var n in Enumerable.Range(2, 9)) kde.Assets(Beta, $"6.0.0-beta{n}");
        Check((await source.GetVersionsAsync(app, ReleaseChannel.Beta)).Count == 9, "Beta directory budget must be bounded.");

        await source.RefreshCatalogAsync();
        kde.Malformed(Beta);
        await Throws<InvalidDataException>(() => source.GetVersionsAsync(app, ReleaseChannel.Beta));
        kde.List(Beta, "6.0.0-beta3/");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kde.AfterRead = (url, token) =>
        {
            if (url != Beta) return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(token);
        };
        var pending = source.GetVersionsAsync(app, ReleaseChannel.Beta);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            kde.AfterRead = null;
            kde.List(Beta, "updates/");
            await source.RefreshCatalogAsync();
            var fresh = await source.GetVersionsAsync(app, ReleaseChannel.Beta).WaitAsync(TimeSpan.FromSeconds(5));
            Check(fresh.Count == 0, "A new Beta selection waited for or reused a superseded index.");
        }
        finally { release.TrySetResult(); }
        Check((await pending).Count == 0, "A pre-refresh response revived a stale Beta.");
    }

    private sealed class KdeIndex : HttpMessageHandler
    {
        public readonly ConcurrentDictionary<string, int> Requests = new();
        private readonly Dictionary<string, byte[]> _routes = new();
        private readonly HashSet<string> _failed = new();
        public Func<string, CancellationToken, Task>? AfterRead;
        public void Fail(string root) => _failed.Add(root);
        public void Restore(string root) => _failed.Remove(root);
        public void Malformed(string url) => _routes[url] = "<html>Not a directory index.</html>"u8.ToArray();

        public KdeIndex()
        {
            List(Stable, "5.3.4.1/", "5.3.5/", "6.0.5/", "6.0.5/", "FastSketchPlugin-1.1.0/",
                "updates/", "6.1.0-beta1/", "https://elsewhere.invalid/7.0.0/", "../7.0.0/");
            foreach (var v in new[] { "5.3.4.1", "5.3.5", "6.0.5" }) Assets(Stable, v);
            List(Attic, "6.0.5/", "6.0.4.1/", "6.0.4/", "5.3.4/", "5.3.3/", "5.2.16/", "5.2.9/", "5.2.10/",
                "5.1.4/", "5.1.5/", "5.0.8/", "4.4.3/", "4.4.8/", "3.1.3-beta.1/", "5.2.12-android/");
            foreach (var v in new[] { "6.0.5", "6.0.4.1", "5.3.4", "5.3.3", "5.2.16", "5.2.10", "5.1.5" }) Assets(Attic, v);
            List(Attic + "4.4.3/", "krita-x64-4.4.3.zip", "krita-x86-4.4.3.zip", "krita-x86-4.4.3-dbg.zip");
            List(Attic + "5.1.4/", "krita-5.1.4.tar.xz"); // A source-only directory is not an installable version.
            List(Beta, "6.0.0-beta10/", "6.0.0-beta3/", "6.0.0-beta2/", "5.3.0-beta3/", "5.2.3-beta1/",
                "5.2.0-rc1/", "5.3.0-prealpha-fast-sketch/", "6.1.0-alpha1/", "6.1.0/", "updates/");
            foreach (var v in new[] { "6.0.0-beta10", "6.0.0-beta3", "6.0.0-beta2", "5.3.0-beta3" }) Assets(Beta, v);
            List(Beta + "5.2.3-beta1/", "krita-5.2.3-beta1.zip", "krita-5.2.3-beta1-x86_64.appimage");
            _routes[Stable + "6.0.5/krita-x64-6.0.5.zip"] = HubFixture.Zip(
                ("krita-x64-6.0.5/bin/krita.exe", "fixture"), ("krita-x64-6.0.5/share/krita/brush", "brush"));
            _routes[Stable + "6.0.5/krita-6.0.5-x86_64.AppImage"] = [0x7f, 0x45, 0x4c, 0x46];
        }

        public void Assets(string root, string v) => List(root + v + "/", $"krita-x64-{v}.zip", $"krita-x64-{v}-dbg.zip",
            $"krita-x64-{v}-setup.exe", $"krita-x64-{v}.zip.sha256", $"krita-x64-{v}.zip?download=1",
            $"krita-{v}-x86_64." + (v == "5.1.5" ? "appimage" : "AppImage"), $"krita-{v}-x86_64.AppImage.sig",
            $"krita-{v}-x86_64.AppImage.zsync", $"krita-{v}.tar.xz", $"krita-{v}.dmg", $"krita-{v}.zip",
            $"krita-arm64-v8a-{v}-release-signed.apk", $"../krita-x86-{v}.zip", "krita-x64-8.0.1.zip",
            "https://elsewhere.invalid/krita-x64-8.0.1.zip", "gmic_krita_qt-x86_64.appimage");

        // KDE's Apache-style table repeats each href (icon + text); the text is not the package identity.
        public void List(string url, params string[] names)
        {
            var html = "<table>" + string.Concat(names.Prepend(new Uri(new Uri(url), "../").AbsolutePath)
                .Select(n => $"<tr><td><a href=\"{n}\"><img></a></td><td><a href=\"{n}\">...</a></td></tr>")) + "</table>";
            _routes[url] = System.Text.Encoding.UTF8.GetBytes(html);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            Requests.AddOrUpdate(url, 1, (_, n) => n + 1);
            if (_failed.Contains(url)) return new(HttpStatusCode.ServiceUnavailable);
            if (!_routes.TryGetValue(url, out var data)) throw new InvalidOperationException($"Unexpected Krita request: {url}");
            if (AfterRead is { } pause) await pause(url, token);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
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
