using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class LatestInstallerTests
{
    public static async Task RunAsync()
    {
        await LifecycleAsync();
        await CollisionsAsync();
        await KeylessAsync();
    }

    private static InstallRequest Tracked(InstallRequest request, ReleaseChannel channel = ReleaseChannel.Release,
        string? key = "test:native")
    {
        var package = request.Package with { UpdateKey = key };
        return request with
        {
            TrackLatest = true, CatalogKey = "fixture", Package = package,
            Version = request.Version with { Channel = channel, Packages = [package] }
        };
    }

    private static async Task LifecycleAsync()
    {
        using var f = new HubFixture();
        var one = Tracked(await f.RequestAsync("1.0"));
        var two = Tracked(await f.RequestAsync("2.0"));
        var installer = new AppInstaller();
        await RejectAsync(() => installer.UpdateAsync(one, f.Source)); // Update requires an installed slot.
        var pinned = await installer.InstallAsync(one with { TrackLatest = false }, f.Source);
        var latest = await installer.InstallAsync(one, f.Source);
        var beta = await installer.InstallAsync(Tracked(two, ReleaseChannel.Beta), f.Source);
        Check(latest.IsLatest && latest.TrackedChannel == ReleaseChannel.Release && latest.Version == "1.0" &&
            latest.FolderName == "latest" && latest.PackageKey == one.Package.UpdateKey &&
            latest.CatalogKey == one.CatalogKey && latest.LaunchFile == f.Readme("latest"), "Incorrect Latest descriptor.");
        Check(!pinned.IsLatest && pinned.FolderName == "1.0" && beta.FolderName == "latest-beta" &&
            beta.LaunchFile == f.Readme("latest-beta") && InstalledApp.LatestFolder(ReleaseChannel.Alpha) == "latest-alpha" &&
            InstalledApp.LatestFolder(ReleaseChannel.Testing) == "latest-testing", "Wrong slot paths.");
        installer = new AppInstaller();
        Check(installer.ListInstalled(f.Root).ToHashSet().SetEquals([latest, beta, pinned]), "Installation markers did not round-trip.");

        f.SetPackage("1.0", []); // An up-to-date slot must not be downloaded or reinstalled.
        Check(await installer.UpdateAsync(one, f.Source) == latest, "Same-version update changed the descriptor.");
        f.SetPackage("1.0", HubFixture.PortableZip("one"));
        await RejectAsync(() => installer.InstallAsync(two, f.Source));
        await RejectAsync(() => installer.RepairAsync(two, f.Source));
        foreach (var other in new[]
        {
            one with { App = one.App with { Id = "unrelated" } },
            one with { CatalogKey = "other" },
            one with { CatalogKey = null },
            Tracked(one, key: "test:alternate"),
            Tracked(one, key: null)
        })
        {
            await RejectAsync(() => installer.UpdateAsync(other, f.Source));
            await RejectAsync(() => installer.RepairAsync(other, f.Source));
        }

        // Fail after placement (a hook, then a missing launch target); old bytes and
        // marker must both be restored before a retry is allowed.
        var badHook = OperatingSystem.IsWindows() ? ("install.bat", "@exit /b 31\r\n") : ("install.sh", "exit 31\n");
        foreach (var broken in new[] {
            HubFixture.Zip(("metadata.xml", HubFixture.Metadata), ("readme.txt", "bad"), badHook),
            HubFixture.Zip(("metadata.xml", HubFixture.Metadata)) })
        {
            f.SetPackage("2.0", broken);
            await RejectAsync(() => installer.UpdateAsync(two, f.Source));
            Check(installer.ListInstalled(f.Root).ToHashSet().SetEquals([latest, beta, pinned]) &&
                File.ReadAllText(latest.LaunchFile) == "one", "Failed update damaged the previous installation.");
        }

        (string, string) Hook(string verb) => OperatingSystem.IsWindows()
            ? ($"{verb}.bat", $"@>hook.txt echo {verb}\r\n")
            : ($"{verb}.sh", $"echo {verb} > hook.txt\n");
        f.SetPackage("2.0", HubFixture.Zip(("metadata.xml", HubFixture.Metadata), ("readme.txt", "new"), Hook("install"), Hook("repair")));
        var updated = await installer.UpdateAsync(two, f.Source);
        var mark = Path.Combine(f.VersionDirectory("latest"), "hook.txt");
        Check(updated == (latest with { Version = "2.0" }) && File.ReadAllText(mark).Trim() == "install" &&
            File.ReadAllText(updated.LaunchFile) == "new", "Update did not install the new version into the existing slot.");
        await RejectAsync(() => installer.UninstallAsync(latest));
        await RejectAsync(() => installer.RepairAsync(one, f.Source));
        File.Delete(updated.LaunchFile);
        Check(installer.ListInstalled(f.Root).Contains(updated), "An incomplete Latest install was not discoverable for repair.");
        await installer.RepairAsync(two, f.Source);
        Check(File.ReadAllText(updated.LaunchFile) == "new" && File.ReadAllText(mark).Trim() == "repair", "Incorrect Latest repair hook.");
        await installer.UninstallAsync(installer.ListInstalled(f.Root).Single(i => i.FolderName == "latest"));
        Check(installer.ListInstalled(f.Root).ToHashSet().SetEquals([beta, pinned]) &&
            File.ReadAllText(beta.LaunchFile) == "two" && File.ReadAllText(pinned.LaunchFile) == "one" &&
            !Directory.Exists(f.VersionDirectory("latest")), "Latest operations affected another slot.");
    }

    private static async Task CollisionsAsync()
    {
        using var f = new HubFixture();
        var request = Tracked(await f.RequestAsync("1.0"));
        var installer = new AppInstaller();
        var dir = f.VersionDirectory("latest");
        Directory.CreateDirectory(dir);
        File.WriteAllText(f.Readme("latest"), "keep");
        await RejectAsync(() => installer.InstallAsync(request, f.Source));
        await RejectAsync(() => installer.UpdateAsync(request, f.Source));
        await RejectAsync(() => installer.RepairAsync(request, f.Source));
        Check(File.ReadAllText(f.Readme("latest")) == "keep", "Overwrote unmanaged Latest folder.");

        // A pre-feature, unkeyed marker whose *actual pinned version* is "latest".
        File.WriteAllText(Path.Combine(dir, ".simpleapphub-install.json"),
            """{"AppId":"demo","Name":"Demo","Version":"latest","Launch":"readme.txt"}""");
        var legacy = installer.ListInstalled(f.Root).Single();
        Check(!legacy.IsLatest && legacy.Version == "latest" && legacy.FolderName == "latest", "Inferred tracking from a directory name.");
        var namedLatest = request with { Version = request.Version with { Version = "latest" } };
        await RejectAsync(() => installer.InstallAsync(namedLatest, f.Source));
        await RejectAsync(() => installer.UpdateAsync(namedLatest, f.Source));
        await RejectAsync(() => installer.RepairAsync(namedLatest, f.Source));
        await RejectAsync(() => installer.UninstallAsync(legacy with { TrackedChannel = ReleaseChannel.Release }));
        Check(File.ReadAllText(legacy.LaunchFile) == "keep", "Tracked operation overwrote a pinned installation.");
        await installer.UninstallAsync(legacy);

        var tracked = await installer.InstallAsync(namedLatest, f.Source);
        var pinned = namedLatest with { TrackLatest = false };
        await RejectAsync(() => installer.InstallAsync(pinned, f.Source));
        await RejectAsync(() => installer.UpdateAsync(pinned, f.Source));
        await RejectAsync(() => installer.RepairAsync(pinned, f.Source));
        await RejectAsync(() => installer.UninstallAsync(tracked with { TrackedChannel = null }));
        Check(installer.ListInstalled(f.Root).Single() == tracked, "Pinned operation overwrote a tracked install.");
        var moved = f.VersionDirectory("latest-beta");
        Directory.Move(dir, moved);
        Check(installer.ListInstalled(f.Root).Count == 0, "A marker in the wrong channel folder was accepted.");
        await RejectAsync(() => installer.UpdateAsync(Tracked(namedLatest, ReleaseChannel.Beta), f.Source));
        Check(File.ReadAllText(f.Readme("latest-beta")) == "one", "Overwrote a misplaced slot.");
    }

    private static async Task KeylessAsync()
    {
        using var f = new HubFixture();
        var installer = new AppInstaller();
        var one = Tracked(await f.RequestAsync("1.0"), key: null) with { CatalogKey = null };
        var two = Tracked(await f.RequestAsync("2.0"), key: null) with { CatalogKey = null };
        var original = await installer.InstallAsync(one, f.Source);
        await RejectAsync(() => installer.UpdateAsync(one with { CatalogKey = "unrelated" }, f.Source));
        await RejectAsync(() => installer.UpdateAsync(one, new OtherSource()));

        var renamed = two.Package with { FileName = "demo-2.zip" };
        var ambiguous = two with { Package = renamed, Version = two.Version with { Packages = [renamed, two.Package] } };
        await RejectAsync(() => installer.UpdateAsync(ambiguous, f.Source));
        var duplicateName = two.Package with { DownloadUri = f.AssetUri("2.0", f.OtherArchPackage) };
        await RejectAsync(() => installer.UpdateAsync(two with { Version = two.Version with { Packages = [two.Package, duplicateName] } }, f.Source));
        Check(installer.ListInstalled(f.Root).Single() == original, "Ambiguous keyless update replaced the install.");
        var single = two with { Package = renamed, Version = two.Version with { Packages = [renamed] } };
        var updated = await installer.UpdateAsync(single, f.Source);
        Check(updated.Version == "2.0" && updated.PackageKey == null && File.ReadAllText(updated.LaunchFile) == "two",
            "A single-target plugin without update keys could not update a renamed asset.");
    }

    private sealed class OtherSource : IAppSourcePlugin
    {
        public string Id => "other";
        public string Name => Id;
        public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken token) => throw new NotSupportedException();
        public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken token) => throw new InvalidOperationException("Wrong source was opened.");
    }

    private static async Task RejectAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return; }
        throw new InvalidOperationException("The installer accepted an invalid operation.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
