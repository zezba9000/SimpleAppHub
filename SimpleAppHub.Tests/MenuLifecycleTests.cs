using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class MenuLifecycleTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var fixture = new HubFixture();
        using var offline = new HttpClient(new NoNetwork());
        var menuDirectory = Path.Combine(fixture.DirectoryPath, "user menu");
        var menu = new Menu(menuDirectory);
        await ManifestLifecycleAsync(fixture, menu);
        await MappedPassengerAsync(fixture, menu, offline);
        await LegacyMenusAsync(fixture, menu);
    }

    private static async Task LegacyMenusAsync(HubFixture f, Menu menu)
    {
        var installer = menu.NewInstaller();
        var dir = f.VersionDirectory("older");
        Directory.CreateDirectory(dir);
        string fallback = Path.Combine(dir, "catalog-tool.exe");
        string preferred = Path.Combine(dir, "manifest-tool.exe");
        File.WriteAllText(fallback, "old launch target");
        File.WriteAllText(preferred, "preferred target");
        File.WriteAllText(Path.Combine(dir, "metadata.xml"), Manifest(Path.GetFileName(preferred)));
        File.WriteAllText(Path.Combine(dir, InstallerFiles.Marker),
            """{"AppId":"demo","Name":"Demo","Version":"older","Launch":"catalog-tool.exe","CatalogKey":"known","SkipPackageHooks":true}""");
        var sources = new Dictionary<string, AppMenuPolicy> { ["known"] = AppMenuPolicy.ManifestOrCatalog };
        await installer.RegisterExistingMenusAsync(f.Root, sources, default);
        await installer.RegisterExistingMenusAsync(f.Root, sources, default);
        var upgraded = installer.ListInstalled(f.Root).Single();
        Check(upgraded.LaunchFile == preferred && File.Exists(fallback), "Legacy menu migration lost manifest precedence or changed the payload.");
        menu.Expect(preferred);
        await menu.NewInstaller().UninstallAsync(upgraded);
        menu.Expect();
    }

    private static async Task ManifestLifecycleAsync(HubFixture f, Menu menu)
    {
        var installer = menu.NewInstaller();
        f.SetCatalog(("3.0", "Release", [f.NativePackage]), ("2.0", "Release", [f.NativePackage]), ("1.0", "Release", [f.NativePackage]));
        var one = (await f.RequestAsync("1.0")) with { TrackLatest = true, CatalogKey = "fixture" };
        var two = (await f.RequestAsync("2.0")) with { TrackLatest = true, CatalogKey = "fixture" };
        var three = (await f.RequestAsync("3.0")) with { TrackLatest = true, CatalogKey = "fixture" };
        var pin = one with { TrackLatest = false };
        var otherRoot = Path.Combine(f.DirectoryPath, "second root");
        const string firstLaunch = "bin/old tool.exe";
        const string nextLaunch = "tools/new/new tool.exe";
        f.SetPackage("1.0", ManifestZip(firstLaunch, "first"));
        var pinned = await installer.InstallAsync(pin, f.Source);
        menu.KeepUnrelatedCopy(menu.Expect(pinned.LaunchFile)[pinned.LaunchFile]);
        var rolling = await installer.InstallAsync(one, f.Source);
        var elsewhere = await installer.InstallAsync(one with { Root = otherRoot }, f.Source);
        menu.Expect(pinned.LaunchFile, rolling.LaunchFile, elsewhere.LaunchFile);

        // A broken, supplied legacy manifest still invalidates the package. A plausible binary is not a fallback.
        foreach (var broken in new[] { "not a ZIP"u8.ToArray(),
            HubFixture.Zip(("metadata.xml", "<broken"), ("Demo.exe", "decoy")),
            HubFixture.Zip(("metadata.xml", Manifest("not-shipped.exe")), ("Demo.exe", "decoy")) })
        {
            f.SetPackage("2.0", broken);
            await MustFailAsync(() => installer.UpdateAsync(two, f.Source));
            menu.Expect(pinned.LaunchFile, rolling.LaunchFile, elsewhere.LaunchFile);
            Check(installer.ListInstalled(f.Root).Contains(rolling) && File.ReadAllText(rolling.LaunchFile) == "first",
                "Failed update replaced the previous marker or working launcher.");
        }

        f.SetPackage("2.0", ManifestZip(nextLaunch, "second"));
        var updated = await installer.UpdateAsync(two, f.Source);
        Check(updated.LaunchFile == Path.GetFullPath(Path.Combine(f.VersionDirectory("latest"), nextLaunch)) &&
            !File.Exists(rolling.LaunchFile), "The update did not replace the nested launcher.");
        var links = menu.Expect(pinned.LaunchFile, updated.LaunchFile, elsewhere.LaunchFile);

        // Fail after placement: a valid replacement manifest advertises a different menu target,
        // but the repair hook fails and the previous payload and shortcut must survive.
        var hook = OperatingSystem.IsWindows() ? ("repair.bat", "@exit /b 19\r\n") : ("repair.sh", "exit 19\n");
        f.SetPackage("2.0", ManifestZip("bad/replacement.exe", "bad", hook));
        var linkBefore = File.ReadAllBytes(links[updated.LaunchFile]);
        await MustFailAsync(() => installer.RepairAsync(two, f.Source));
        var after = menu.Expect(pinned.LaunchFile, updated.LaunchFile, elsewhere.LaunchFile);
        Check(linkBefore.SequenceEqual(File.ReadAllBytes(after[updated.LaunchFile])) &&
            File.ReadAllText(updated.LaunchFile) == "second", "Failed repair changed the previous shortcut or payload.");

        File.Delete(after[updated.LaunchFile]);
        File.Delete(updated.LaunchFile);
        f.SetPackage("2.0", ManifestZip(nextLaunch, "fixed"));
        await installer.RepairAsync(two, f.Source);
        Check(File.ReadAllText(updated.LaunchFile) == "fixed", "Repair did not restore the launcher.");
        menu.Expect(pinned.LaunchFile, updated.LaunchFile, elsewhere.LaunchFile);

        // No declaration in either source: retain the files, never guess Demo.exe, and retire the old shortcut.
        f.SetPackage("3.0", HubFixture.Zip(("Demo.exe", "not declared"), ("docs/readme", "files only")));
        var filesOnly = await installer.UpdateAsync(three, f.Source);
        var filesOnlyPin = await installer.InstallAsync(three with { TrackLatest = false }, f.Source);
        var reopened = menu.NewInstaller();
        foreach (var copy in new[] { filesOnly, filesOnlyPin })
        {
            Check(copy.LaunchFile == string.Empty && !string.IsNullOrWhiteSpace(copy.MenuWarning) &&
                File.ReadAllText(Path.Combine(copy.Root, copy.Name, copy.FolderName, "Demo.exe")) == "not declared" &&
                reopened.ListInstalled(copy.Root).Contains(copy), "Files-only install, warning or offline discovery was lost.");
        }
        menu.Expect(pinned.LaunchFile, elsewhere.LaunchFile);
        await reopened.UninstallAsync(reopened.ListInstalled(f.Root).Single(a => a == filesOnlyPin));
        Check(!Directory.Exists(f.VersionDirectory("3.0")), "Uninstall did not remove the files-only pin.");
        f.SetPackage("3.0", ManifestZip(nextLaunch, "launchable again"));
        await reopened.RepairAsync(three, f.Source);
        updated = reopened.ListInstalled(f.Root).Single(a => a.IsLatest);
        Check(File.ReadAllText(updated.LaunchFile) == "launchable again" && string.IsNullOrEmpty(updated.MenuWarning),
            "Repair did not restore the declared launcher and clear the files-only warning.");
        menu.Expect(pinned.LaunchFile, updated.LaunchFile, elsewhere.LaunchFile);

        // Rediscover from disk with no source supplied and no metadata.xml to identify the shortcut.
        foreach (var slot in new[] { pinned, updated, elsewhere })
            File.Delete(Path.Combine(slot.Root, slot.Name, slot.FolderName, "metadata.xml"));
        var restarted = menu.NewInstaller();
        await restarted.UninstallAsync(restarted.ListInstalled(f.Root).Single(a => !a.IsLatest));
        menu.Expect(updated.LaunchFile, elsewhere.LaunchFile);
        await restarted.UninstallAsync(restarted.ListInstalled(f.Root).Single());
        menu.Expect(elsewhere.LaunchFile);
        await restarted.UninstallAsync(restarted.ListInstalled(otherRoot).Single());
        menu.Expect();
    }

    private static byte[] ManifestZip(string target, string text, params (string, string)[] hooks) =>
        HubFixture.Zip([("metadata.xml", Manifest(target)), (target, text), .. hooks]);

    private static string Manifest(string target) => $"<metadata><launch>{target}</launch></metadata>";

    private static async Task MappedPassengerAsync(HubFixture f, Menu menu, HttpClient offline)
    {
        var os = OperatingSystem.IsWindows() ? "win" : "linux";
        var feed = Path.Combine(f.DirectoryPath, "passenger.json");
        var zip = Path.Combine(f.DirectoryPath, "Passenger.zip");
        File.WriteAllText(feed, """
            {"apps":[{"id":"zaneris.passenger","name":"Passenger","publisher":"p","category":"IDE","description":"d",
            "repository":"https://repo.invalid/passenger","versions":[{"version":"1","channel":"Release",
            "packageTargets":{"HOST":{"x64":{"url":"Passenger.zip","launch":"vendor/bin/Passenger.exe"}}}}]}]}
            """.Replace("HOST", os));
        IAppSourcePlugin source = new CodeReposSource(offline, new Uri(feed));
        var app = (await source.GetCatalogAsync()).Single();
        var version = (await source.GetVersionsAsync(app)).Single();
        var request = new InstallRequest(app, version, version.Packages.Single(), f.Root);
        var dir = Path.Combine(f.Root, app.Name, version.Version);
        var catalogLaunch = Path.Combine(dir, "bin", "Passenger.exe");
        const string manifestRelative = "tools/start passenger.exe";
        var manifestLaunch = Path.GetFullPath(Path.Combine(dir, manifestRelative));
        var installer = menu.NewInstaller();
        void WriteArchive(string? manifest, bool includeCatalogLauncher = true)
        {
            // Even a valid manifest must not turn a mapped portable package into a scripted one.
            List<(string, string)> files = [("vendor/" + manifestRelative, "manifest")];
            if (includeCatalogLauncher) files.Add(("vendor/bin/Passenger.exe", "catalog"));
            foreach (var hook in new[] { "install", "repair", "uninstall" })
            {
                files.Add(($"vendor/{hook}.bat", "@exit /b 31\r\n"));
                files.Add(($"vendor/{hook}.sh", "exit 31\n"));
            }
            if (manifest != null) files.Add(("vendor/metadata.xml", manifest));
            File.WriteAllBytes(zip, HubFixture.Zip(files.ToArray()));
        }

        foreach (var manifest in new[] { null, "<broken", Manifest("not-shipped.exe"), Manifest("../outside.exe") })
        {
            WriteArchive(manifest);
            var installed = await installer.InstallAsync(request, source);
            Check(installed.LaunchFile == catalogLaunch && File.ReadAllText(catalogLaunch) == "catalog",
                "Missing or invalid portable metadata must fall back to the declared catalog launcher.");
            menu.Expect(catalogLaunch);
            await installer.UninstallAsync(installed);
            menu.Expect();
        }

        WriteArchive(Manifest(manifestRelative));
        var passenger = await installer.InstallAsync(request, source);
        Check(passenger.LaunchFile == manifestLaunch && File.ReadAllText(manifestLaunch) == "manifest" &&
            File.Exists(catalogLaunch), "Valid metadata must override the catalog for both launch paths.");
        menu.Expect(manifestLaunch);
        WriteArchive(null);
        await installer.RepairAsync(request, source);
        var repaired = menu.NewInstaller().ListInstalled(f.Root).Single();
        Check(repaired.LaunchFile == catalogLaunch, "Repair retained the old manifest launcher instead of using the catalog.");
        menu.Expect(catalogLaunch);
        await installer.UninstallAsync(repaired);

        WriteArchive(Manifest(manifestRelative), includeCatalogLauncher: false);
        var staleCatalog = await installer.InstallAsync(request, source);
        Check(staleCatalog.LaunchFile == manifestLaunch && !File.Exists(catalogLaunch),
            "A stale catalog path must not invalidate a working manifest launcher.");
        menu.Expect(manifestLaunch);
        var offlineInstaller = menu.NewInstaller();
        File.Delete(Path.Combine(dir, "metadata.xml"));
        await offlineInstaller.UninstallAsync(offlineInstaller.ListInstalled(f.Root).Single());
        menu.Expect();

        WriteArchive(Manifest(manifestRelative));
        var optedOut = await installer.InstallAsync(request, new ForwardingSource(source));
        menu.Expect();
        await installer.UninstallAsync(optedOut);
        WriteArchive(null); // Like portable Blender/Krita, the upstream archive has no hub metadata.
        var launcherSource = new InstalledLauncherSource(source);
        var upstream = await installer.InstallAsync(request, launcherSource);
        menu.Expect(catalogLaunch);
        WriteArchive(Manifest(manifestRelative));
        await installer.RepairAsync(request, launcherSource);
        menu.Expect(catalogLaunch); // This policy must ignore even a valid, conflicting metadata.xml.
        var restarted = menu.NewInstaller();
        File.Delete(feed);
        File.Delete(zip);
        await restarted.UninstallAsync(restarted.ListInstalled(upstream.Root).Single());
        menu.Expect();
    }

    private sealed class Menu(string menuDirectory)
    {
        private readonly string extension = OperatingSystem.IsWindows() ? ".lnk" : ".desktop";
        private readonly StringComparer paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private string? unrelated;
        private byte[]? original;

        public AppInstaller NewInstaller() => new AppInstaller(new AppMenuShortcuts(menuDirectory));

        public void KeepUnrelatedCopy(string shortcut)
        {
            // A real, independently named user shortcut to the same target: uninstall must not sweep by target.
            unrelated = Path.Combine(Path.GetDirectoryName(shortcut)!, "My personal shortcut" + extension);
            File.Copy(shortcut, unrelated);
            original = File.ReadAllBytes(unrelated);
        }

        public Dictionary<string, string> Expect(params string[] targets)
        {
            if (unrelated != null)
                Check(File.Exists(unrelated) && File.ReadAllBytes(unrelated).SequenceEqual(original!),
                    "A menu operation touched the unrelated shortcut.");
            var found = new Dictionary<string, string>(paths);
            foreach (var path in Directory.Exists(menuDirectory)
                ? Directory.EnumerateFiles(menuDirectory, "*" + extension, SearchOption.AllDirectories) : [])
            {
                if (paths.Equals(path, unrelated)) continue;
                var target = OperatingSystem.IsWindows() ? WindowsTarget(path) : DesktopTarget(path);
                Check(found.TryAdd(target, path), $"Duplicate menu target: {target}");
            }
            Check(found.Keys.ToHashSet(paths).SetEquals(targets),
                $"Expected menu targets [{string.Join(", ", targets)}]; found [{string.Join(", ", found.Keys)}].");
            return found;
        }

        [SupportedOSPlatform("windows")]
        private static string WindowsTarget(string path)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
            try
            {
                dynamic shortcut = shell.CreateShortcut(path);
                try { return (string)shortcut.TargetPath; }
                finally { Marshal.FinalReleaseComObject(shortcut); }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }

        private static string DesktopTarget(string path)
        {
            // Read the Exec argument, not the display name, comment, or working directory.
            var value = File.ReadLines(path).Single(s => s.StartsWith("Exec=", StringComparison.Ordinal))[5..];
            var exec = Regex.Replace(value, @"\\([\\strn])", m => m.Groups[1].Value switch
                { "s" => " ", "t" => "\t", "r" => "\r", "n" => "\n", _ => "\\" });
            var target = Regex.Match(exec, """(?:^| )(?:"(?<path>/(?:\\.|[^"\\])*)"|(?<path>/\S+))$""");
            Check(target.Success, $"Expected an absolute target argument in {path}: {exec}");
            return Regex.Replace(target.Groups["path"].Value, """\\(["\\`$])""", "$1").Replace("%%", "%");
        }
    }

    private class ForwardingSource(IAppSourcePlugin inner) : IAppSourcePlugin
    {
        public string Id => "third-party-fixture";
        public string Name => Id;
        public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken token) => inner.GetCatalogAsync(token);
        public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken token) => inner.GetVersionsAsync(app, token);
        public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken token) => inner.OpenPackageAsync(package, token);
    }

    private sealed class InstalledLauncherSource(IAppSourcePlugin inner) : ForwardingSource(inner), IAppSourcePlugin
    {
        public AppMenuPolicy MenuPolicy => AppMenuPolicy.InstalledLauncher;
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException($"Unexpected network request: {request.RequestUri}");
    }

    private static async Task MustFailAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Xml.XmlException) { return; }
        throw new InvalidOperationException("The failing package operation unexpectedly succeeded.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
