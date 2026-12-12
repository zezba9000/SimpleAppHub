using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.Blender;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Plugin.Krita;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--verify-blender" or "--verify-krita"] or ["--verify-blender" or "--verify-krita", "beta"])
        {
            using var client = new HttpClient();
            IAppSourcePlugin source = args[0] == "--verify-krita" ? new KritaSource(client) : new BlenderSource(client);
            try { await PublishedPortableSmoke.RunAsync(source, args.Length == 2 ? ReleaseChannel.Beta : ReleaseChannel.Release); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--verify-published"])
        {
            try { await PublishedCatalogSmoke.RunAsync(); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--verify-godot-rate-limit"])
        {
            try { await PublishedGodotPicker.RunAsync(); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--verify-passenger"] or ["--verify-passenger", _])
        {
            try
            {
                using var client = new HttpClient();
                var uri = args.Length == 1 ? HubSettings.DefaultCatalog : HubSettings.ParseCatalog(args[1]);
                var feed = new CatalogFeed(uri, () => new CodeReposSource(client, uri));
                await PublishedPortableSmoke.RunAsync(feed.Source, ReleaseChannel.Release, "zaneris.passenger", feed.Key);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (args is ["--verify-discovery", var root, .. var versions])
        {
            try { ExpectVersions(TestHost.Installer(root), root, versions); return 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        (string Name, Func<Task> Run)[] scenarios =
        [
            ("Catalog, release order, package download and platform warnings", CatalogAsync),
            ("Optional catalog and plugin project websites", CatalogWebsiteTests.RunAsync),
            ("Website icon discovery, decoding and fallback", WebsiteIconTests.RunAsync),
            ("Installed icons from package-local launchers and artwork", InstalledIconTests.RunAsync),
            ("Catalog website links, asynchronous row icons and offline installed artwork", IconRowsTests.RunAsync),
            ("Source menu policies and third-party opt-in default", SourceMenuPoliciesAsync),
            ("Application menu file formats, targets and ownership", AppMenuFileTests.RunAsync),
            ("Application menu entries across install, repair, update and uninstall", MenuLifecycleTests.RunAsync),
            ("Persistent HTTP catalog cache, freshness, revalidation and fallback", CatalogCacheTests.RunAsync),
            ("Host OS families, aliases and releases without host builds", CatalogHostFamilyAsync),
            ("Explicit catalog platform and architecture mappings", PackageMappingTests.RunAsync),
            ("GitHub pointer discovery, mapped assets and tracked updates", CodeReposDiscoveryTests.GitHubAsync),
            ("Recent release limit and GitHub picker discovery without API quota", CodeReposDiscoveryTests.RecentAndRateLimitedAsync),
            ("GitLab pointer discovery, pagination and conventional assets", CodeReposDiscoveryTests.GitLabAsync),
            ("Repository discovery cancellation, failure isolation and retry", CodeReposDiscoveryTests.FailuresAsync),
            ("Minimal repository pointers, asset rules and release cache refresh", CodeReposDiscoveryTests.PointerRulesAsync),
            ("Portable Passenger archive extraction and lifecycle", PassengerArchiveTests.RunAsync),
            ("Blender portable releases and platform selection", BlenderSourceTests.RunAsync),
            ("Blender channel switching with an outstanding release lookup", BlenderChannelPageTests.RunAsync),
            ("Krita portable builds, version discovery and platform selection", KritaSourceTests.RunAsync),
            ("Krita catalog install, disable, offline rediscovery and re-enable", KritaPageTests.RunAsync),
            ("Single-file AppImage lifecycle", AppImageTests.RunAsync),
            ("Upstream portable archive lifecycle", PortableArchiveTests.RunAsync),
            ("Stable launch paths across archive layouts, repair and update", InstallLayoutTests.RunAsync),
            ("Third-party plugin package lifecycle", PluginStoreTests.RunAsync),
            ("Built-in enable/disable, startup persistence and installed app ownership", BuiltInPluginTests.RunAsync),
            ("Plugins tab, settings, catalog routing and removal across restarts", PluginPageTests.RunAsync),
            ("Portable install, side-by-side update, repair, rediscovery and uninstall", LifecycleAsync),
            ("Latest installation slots, ownership, updates and rollback", LatestInstallerTests.RunAsync),
            ("Latest release selection preserves channel and package variant", LatestPackageTests.RunAsync),
            ("Latest picker, individual updates and updates across install locations", LatestPageTests.RunAsync),
            ("Launcherless install, invalid manifest rollback and recovery", RollbackAsync),
            ("An unmanaged directory at the install destination is preserved", UnmanagedTargetAsync),
            ("Scripted install and uninstall hooks", ScriptsAsync),
            ("Default catalog first run, settings upgrades, deduplication and saved preferences", CatalogSettingsTests.RunAsync),
            ("Build-specific catalog visibility, existing installs and restoring the default", InternalCatalogTests.RunAsync),
#if !BUILT_IN_UPDATES
            ("Store update notice only for a newer stable release", StoreReleaseVersionsAsync),
#endif
            ("Desktop catalog, compatibility dialog, install, restart, repair, uninstall and settings", DesktopSmoke.RunAsync)
        ];
        var failures = 0;
        foreach (var (name, run) in scenarios)
        {
            try
            {
                await run();
                Console.WriteLine($"PASS: {name}");
            }
            catch (Exception e)
            {
                failures++;
                Console.Error.WriteLine($"FAIL: {name}{Environment.NewLine}{e}");
            }
        }
        Console.WriteLine($"{scenarios.Length - failures}/{scenarios.Length} scenarios passed.");
        return failures == 0 ? 0 : 1;
    }

#if !BUILT_IN_UPDATES
    private static Task StoreReleaseVersionsAsync()
    {
        var current = new Version(1, 9, 0);
        const string tags = "https://github.com/zezba9000/SimpleAppHub/releases/tag/";
        void CheckResponse(string? uri, string? expected, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var finalRequest = new HttpRequestMessage(HttpMethod.Head, uri);
            using var response = new HttpResponseMessage(status) { RequestMessage = finalRequest };
            Check(HubRelease.NewerStableVersion(response, current)?.ToString() == expected, $"Unexpected notice for {status}: {uri}");
        }

        CheckResponse(tags + "v1.10.0", "1.10.0");
        CheckResponse(tags + "1.10.0", "1.10.0");
        foreach (string tag in new[] { "v1.9.0", "v1.8.9", "v2.0.0-rc.1", "v2.0.0+build", "v02.0.0", "v2.0", "v2.0.0.0",
            "not-a-version", "v2.0.0/extra", "v2.0.0?tab=assets", "v2.0.0#notes" })
            CheckResponse(tags + tag, null);
        foreach (string? uri in new string?[] { null, "https://github.com/zezba9000/SimpleAppHub/releases/latest",
            "http://github.com/zezba9000/SimpleAppHub/releases/tag/v2.0.0", "https://other.invalid/zezba9000/SimpleAppHub/releases/tag/v2.0.0",
            "https://github.com:444/zezba9000/SimpleAppHub/releases/tag/v2.0.0", "https://github.com/other/SimpleAppHub/releases/tag/v2.0.0",
            "https://github.com/zezba9000/Other/releases/tag/v2.0.0", "https://github.com/zezba9000/SimpleAppHub/tree/v2.0.0" })
            CheckResponse(uri, null);
        foreach (var status in new[] { HttpStatusCode.NoContent, HttpStatusCode.Redirect, HttpStatusCode.Forbidden, HttpStatusCode.NotFound })
            CheckResponse(tags + "v2.0.0", null, status);
        return Task.CompletedTask;
    }
#endif

    private static Task SourceMenuPoliciesAsync()
    {
        using var client = new HttpClient();
        (IAppSourcePlugin Source, AppMenuPolicy Expected)[] cases =
        [
            (new CodeReposSource(client, new Uri("https://example.test/catalog.json")), AppMenuPolicy.ManifestOrCatalog),
            (new BlenderSource(client), AppMenuPolicy.InstalledLauncher),
            (new KritaSource(client), AppMenuPolicy.InstalledLauncher),
            (new GreetingPlugin.GreetingSource(), AppMenuPolicy.None)
        ];
        foreach (var (source, expected) in cases)
            Check(source.MenuPolicy == expected, $"{source.Name}: expected menu policy {expected}, got {source.MenuPolicy}.");
        return Task.CompletedTask;
    }

    private static async Task CatalogAsync()
    {
        using var f = new HubFixture();
        var app = (await f.Source.GetCatalogAsync()).Single();
        var expected = new AppInfo("demo", "Demo", "p", "c", "d", new Uri("https://github.com/org/repo"));
        Check(app == expected, $"Unexpected catalog entry: {app}");
        var versions = await f.Source.GetVersionsAsync(app);
        Check(versions.Select(v => (v.Version, v.Channel)).SequenceEqual(
            [("2.0", ReleaseChannel.Beta), ("1.0", ReleaseChannel.Release)]), "Wrong release order or channel.");
        var packages = versions[0].Packages;
        Check(packages.Count == 2, "Both architectures in the host OS family must be offered.");
        var native = packages.Single(p => p.FileName == f.NativePackage);
        Check(native.PlatformWarning is null, $"Matching generic package warned: {native.PlatformWarning}");
        var otherArch = packages.Single(p => p.FileName == f.OtherArchPackage);
        Check(otherArch.DownloadUri == f.AssetUri("2.0", f.OtherArchPackage), $"Wrong package URL: {otherArch.DownloadUri}");
        Check(!string.IsNullOrWhiteSpace(otherArch.PlatformWarning), "The other architecture has no platform warning.");
        byte[] expectedBytes = HubFixture.PortableZip("fixture-download");
        f.SetPackage("2.0", expectedBytes);
        using var stream = await f.Source.OpenPackageAsync(otherArch);
        using var received = new MemoryStream();
        await stream.CopyToAsync(received);
        Check(expectedBytes.SequenceEqual(received.ToArray()), "Downloaded bytes differ from the selected package.");
    }

    private static async Task CatalogHostFamilyAsync()
    {
        using var f = new HubFixture();
        var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        string[] windows = ["winX-x64.zip", "WINDOWS-arm64.zip", $"win9999.1-{arch}.zip"];
        string[] linux = ["linuxX-x64.zip", "LINUX-arm64.zip", $"linux9999.1-{arch}.zip"];
        string[] mac = ["macosX-x64.zip", "OSX-arm64.zip", $"mac9999.1-{arch}.zip"];
        string[] all = [.. windows, .. linux, .. mac];
        var host = OperatingSystem.IsWindows() ? windows : OperatingSystem.IsLinux() ? linux : mac;
        f.SetCatalog(("3.0", "Release", all.Except(host).ToArray()), ("2.0", "Release", all));

        var app = (await f.Source.GetCatalogAsync()).Single();
        var versions = await f.Source.GetVersionsAsync(app);
        var newest = versions.Single(v => v.Version == "3.0");
        Check(newest.Packages.Count == 0, "A foreign-only release offered packages on this host.");
        var available = versions.First(v => v.Packages.Count > 0);
        Check(available.Version == "2.0", "A foreign-only release displaced the latest available update.");
        Check(available.Packages.Select(p => p.FileName).SequenceEqual(host),
            "The package list did not retain exactly the host-family builds in catalog order.");
        Check(!string.IsNullOrWhiteSpace(available.Packages[^1].PlatformWarning),
            "A native-architecture package for a different OS version must warn.");
    }

    private static async Task LifecycleAsync()
    {
        using var f = new HubFixture();
        var old = await f.RequestAsync("1.0");
        var latest = await f.RequestAsync("2.0");
        IAppInstaller installer = f.NewInstaller();
        var unrelatedFolder = Path.Combine(f.Root, "Demo", "personal");
        Directory.CreateDirectory(unrelatedFolder);
        var unrelatedFile = Path.Combine(unrelatedFolder, "keep.txt");
        var rootFile = Path.Combine(f.Root, "keep.txt");
        File.WriteAllText(unrelatedFile, "keep personal notes");
        File.WriteAllText(rootFile, "keep root file");

        ExpectVersions(installer, f.Root);
        var first = await installer.InstallAsync(old, f.Source);
        CheckDescriptor(first, f, "1.0");
        ExpectVersions(installer, f.Root, "1.0");
        CheckContent(f.Readme("1.0"), "one");

        var second = await installer.UpdateAsync(latest, f.Source);
        CheckDescriptor(second, f, "2.0");
        ExpectVersions(installer, f.Root, "1.0", "2.0");
        CheckContent(f.Readme("1.0"), "one");
        CheckContent(f.Readme("2.0"), "two");

        File.Delete(f.Readme("2.0"));
        ExpectVersions(f.NewInstaller(), f.Root, "1.0", "2.0");
        await installer.RepairAsync(latest, f.Source);
        CheckContent(f.Readme("2.0"), "two");
        CheckContent(f.Readme("1.0"), "one");

        await VerifyInFreshProcessAsync(f.Root, "1.0", "2.0");
        IAppInstaller restarted = f.NewInstaller();
        var discovered = ExpectVersions(restarted, f.Root, "1.0", "2.0");
        var restoredOld = discovered.Single(x => x.Version == "1.0");
        var restoredNew = discovered.Single(x => x.Version == "2.0");
        CheckDescriptor(restoredOld, f, "1.0");
        CheckDescriptor(restoredNew, f, "2.0");
        await restarted.UninstallAsync(restoredOld);
        Check(!Directory.Exists(f.VersionDirectory("1.0")), "Uninstall left the old version's directory.");
        ExpectVersions(restarted, f.Root, "2.0");
        CheckContent(f.Readme("2.0"), "two");
        await restarted.UninstallAsync(restoredNew);
        Check(!Directory.Exists(f.VersionDirectory("2.0")), "Uninstall left the new version's directory.");
        ExpectVersions(f.NewInstaller(), f.Root);
        CheckContent(unrelatedFile, "keep personal notes");
        CheckContent(rootFile, "keep root file");
    }

    private static async Task RollbackAsync()
    {
        using var f = new HubFixture();
        var old = await f.RequestAsync("1.0");
        var latest = await f.RequestAsync("2.0");
        IAppInstaller installer = f.NewInstaller();
        (string, string) FailingHook(string action) => OperatingSystem.IsWindows()
            ? ($"{action}.bat", "@exit /b 31\r\n") : ($"{action}.sh", "exit 31\n");
        f.SetPackage("1.0", HubFixture.Zip(("readme.txt", "no metadata"), FailingHook("install"),
            FailingHook("repair"), FailingHook("uninstall")));
        var noLaunch = await installer.InstallAsync(old, f.Source);
        Check(noLaunch.LaunchFile == "", "A package with no declared launcher acquired a launch target.");
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            Check(!string.IsNullOrWhiteSpace(noLaunch.MenuWarning), "A launcherless installation had no warning.");
        CheckContent(f.Readme("1.0"), "no metadata");
        await installer.RepairAsync(old, f.Source);
        var restarted = f.NewInstaller();
        Check(ExpectVersions(restarted, f.Root, "1.0").Single() == noLaunch, "Launcherless install did not survive rediscovery.");
        await restarted.UninstallAsync(noLaunch);
        Check(!Directory.Exists(f.VersionDirectory("1.0")), "Uninstall left the launcherless package on disk.");

        f.SetPackage("1.0", HubFixture.Zip(("metadata.xml", HubFixture.Metadata)));
        await MustFailAsync(() => installer.InstallAsync(old, f.Source), "Install accepted a nonexistent manifest launch target.");
        Check(!Directory.Exists(f.VersionDirectory("1.0")), "Invalid install left a version directory.");
        ExpectVersions(f.NewInstaller(), f.Root);
        f.SetPackage("1.0", HubFixture.PortableZip("original"));
        await installer.InstallAsync(old, f.Source);

        f.SetPackage("2.0", Encoding.UTF8.GetBytes("not a ZIP"));
        await MustFailAsync(() => installer.UpdateAsync(latest, f.Source), "Update accepted a corrupt archive.");
        Check(!Directory.Exists(f.VersionDirectory("2.0")), "Invalid update left a version directory.");
        ExpectVersions(f.NewInstaller(), f.Root, "1.0");
        CheckContent(f.Readme("1.0"), "original");

        f.SetPackage("1.0", HubFixture.Zip(("metadata.xml", "<metadata><launch>missing.txt</launch></metadata>"),
            ("readme.txt", "broken replacement")));
        await MustFailAsync(() => installer.RepairAsync(old, f.Source), "Repair accepted a nonexistent launch file.");
        ExpectVersions(f.NewInstaller(), f.Root, "1.0");
        CheckContent(f.Readme("1.0"), "original");

        f.SetPackage("1.0", HubFixture.PortableZip("repaired"));
        await installer.RepairAsync(old, f.Source);
        f.SetPackage("2.0", HubFixture.PortableZip("updated"));
        await installer.UpdateAsync(latest, f.Source);
        CheckContent(f.Readme("1.0"), "repaired");
        CheckContent(f.Readme("2.0"), "updated");
        foreach (var app in ExpectVersions(f.NewInstaller(), f.Root, "1.0", "2.0"))
            await installer.UninstallAsync(app);
    }

    private static async Task UnmanagedTargetAsync()
    {
        using var f = new HubFixture();
        var request = await f.RequestAsync("1.0");
        Directory.CreateDirectory(f.VersionDirectory("1.0"));
        File.WriteAllText(f.Readme("1.0"), "personal file with a colliding name");
        IAppInstaller installer = f.NewInstaller();
        ExpectVersions(installer, f.Root);
        await MustFailAsync(() => installer.InstallAsync(request, f.Source), "Install took over an unmanaged folder.");
        CheckContent(f.Readme("1.0"), "personal file with a colliding name");
        await MustFailAsync(() => installer.RepairAsync(request, f.Source), "Repair took over an unmanaged folder.");
        CheckContent(f.Readme("1.0"), "personal file with a colliding name");
        ExpectVersions(f.NewInstaller(), f.Root);
    }

    private static async Task ScriptsAsync()
    {
        using var f = new HubFixture();
        // Hooks write only into this scenario's temporary directory. The marks survive
        // removal of the version directory, so deletion alone cannot fake a passing hook.
        const string variable = "SIMPLEAPPHUB_TEST_HOOK_DIR";
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, f.DirectoryPath);
        try
        {
            var windows = OperatingSystem.IsWindows();
            (string, string) Hook(string name) => windows
                ? ($"{name}.bat", $"@echo off\r\nif not defined {variable} exit /b 2\r\n>\"%{variable}%\\{name}.mark\" echo {name}\r\n")
                : ($"{name}.sh", $"#!/bin/sh\nset -eu\nprintf '%s\\n' '{name}' > \"${variable}/{name}.mark\"\n");
            f.SetPackage("1.0", HubFixture.Zip(("metadata.xml", HubFixture.Metadata), ("readme.txt", "scripted"),
                Hook("install"), Hook("uninstall")));
            var request = await f.RequestAsync("1.0");
            IAppInstaller installer = f.NewInstaller();
            var app = await installer.InstallAsync(request, f.Source);
            Check(File.ReadAllText(Path.Combine(f.DirectoryPath, "install.mark")).Trim() == "install",
                "Install hook did not leave its marker.");
            await installer.UninstallAsync(app);
            Check(File.ReadAllText(Path.Combine(f.DirectoryPath, "uninstall.mark")).Trim() == "uninstall",
                "Uninstall hook did not leave its marker.");
            Check(!Directory.Exists(f.VersionDirectory("1.0")), "Scripted version directory was not removed.");
            ExpectVersions(f.NewInstaller(), f.Root);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    private static IReadOnlyList<InstalledApp> ExpectVersions(IAppInstaller installer, string root, params string[] expected)
    {
        var actual = installer.ListInstalled(root);
        Check(actual.All(x => x.AppId == "demo") &&
            actual.Select(x => x.Version).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)),
            $"Expected installed versions [{string.Join(", ", expected)}]; found [{string.Join(", ", actual)}].");
        return actual;
    }

    private static async Task VerifyInFreshProcessAsync(string root, params string[] versions)
    {
        // A second service instance alone would also pass with an in-memory static registry.
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate test runner.");
        var start = new ProcessStartInfo(host) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--verify-discovery");
        start.ArgumentList.Add(root);
        foreach (var version in versions) start.ArgumentList.Add(version);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start discovery check.");
        await child.WaitForExitAsync();
        Check(child.ExitCode == 0, "A fresh process did not discover the installed versions.");
    }

    private static void CheckDescriptor(InstalledApp app, HubFixture f, string version) =>
        Check(app.AppId == "demo" && app.Name == "Demo" && app.Version == version &&
            app.Root == f.Root && app.LaunchFile == f.Readme(version), $"Wrong installed app descriptor: {app}");

    private static void CheckContent(string path, string expected) =>
        Check(File.ReadAllText(path) == expected, $"Unexpected content at '{path}'.");

    private static async Task MustFailAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
