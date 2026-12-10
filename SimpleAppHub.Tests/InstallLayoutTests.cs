using System.Text.Json;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class InstallLayoutTests
{
    public static async Task RunAsync()
    {
        using var f = new HubFixture();
        var installer = new AppInstaller();
        async Task<InstallRequest> Blender(string version)
        {
            var request = await f.RequestAsync(version);
            var prefix = $"blender-{version}/app/";
            var package = request.Package with { PortableLaunchPath = prefix + "blender.exe" };
            f.SetPackage(version, HubFixture.Zip((prefix + "blender.exe", version), (prefix + "assets/data", "data")));
            return request with { TrackLatest = true, CatalogKey = "sample", Package = package,
                Version = request.Version with { Channel = ReleaseChannel.Release, Packages = [package] } };
        }

        var one = await Blender("1.0");
        var two = await Blender("2.0");
        var latest = await installer.InstallAsync(one, f.Source);
        string aliasTarget = Path.Combine(f.VersionDirectory("latest"), "blender.exe");
        Check(latest.LaunchFile == aliasTarget && File.ReadAllText(aliasTarget) == "1.0", "Latest install retained the ZIP wrappers.");
        var updated = await installer.UpdateAsync(two, f.Source);
        Check(updated.LaunchFile == aliasTarget && File.ReadAllText(aliasTarget) == "2.0" &&
            Directory.GetDirectories(f.VersionDirectory("latest")).Select(Path.GetFileName).SequenceEqual(["assets"]) &&
            new AppInstaller().ListInstalled(f.Root).Single() == updated, "Updating changed the shortcut target or left a wrapper.");

        // A pre-flattening marker still launches as recorded; repairing normalizes this pin without touching latest.
        string pin = f.VersionDirectory("1.0");
        string old = Path.Combine(pin, one.Package.PortableLaunchPath!);
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, "old layout");
        File.WriteAllText(Path.Combine(pin, InstallerFiles.Marker), JsonSerializer.Serialize(new
        {
            AppId = one.App.Id, one.App.Name, one.Version.Version, Launch = one.Package.PortableLaunchPath,
            one.CatalogKey, SkipPackageHooks = true
        }));
        Check(File.ReadAllText(installer.ListInstalled(f.Root).Single(i => !i.IsLatest).LaunchFile) == "old layout",
            "Could not discover an install made by the older hub.");
        await installer.RepairAsync(one with { TrackLatest = false }, f.Source);
        var repaired = installer.ListInstalled(f.Root).Single(i => !i.IsLatest);
        Check(repaired.LaunchFile == Path.Combine(pin, "blender.exe") && !File.Exists(old) && File.ReadAllText(aliasTarget) == "2.0",
            "Repair did not normalize the pinned install in isolation.");

        // Retain meaningful structure. A hidden file is a file, and a macOS app bundle is a payload, not a wrapper.
        foreach (var (archivePath, installedPath, sibling) in new[]
        {
            ("wrapper/bin/program", "bin/program", "wrapper/.layout"),
            ("wrapper/bin/program", "bin/program", "wrapper/lib/library"),
            ("wrapper/Editor.app/Contents/MacOS/Editor", "Editor.app/Contents/MacOS/Editor", (string?)null)
        })
        {
            var package = one.Package with { PortableLaunchPath = archivePath };
            var files = new List<(string, string)> { (archivePath, "program") };
            if (sibling != null) files.Add((sibling, "required"));
            f.SetPackage("1.0", HubFixture.Zip(files.ToArray()));
            await installer.RepairAsync(one with { TrackLatest = false, Package = package }, f.Source);
            var app = installer.ListInstalled(f.Root).Single(i => !i.IsLatest);
            Check(app.LaunchFile == Path.GetFullPath(Path.Combine(pin, installedPath)) && File.Exists(app.LaunchFile) &&
                (sibling == null || File.Exists(Path.Combine(pin, sibling["wrapper/".Length..]))),
                $"Damaged the internal layout of {archivePath}.");
        }

        var metadata = await f.RequestAsync("1.0");
        string hook = OperatingSystem.IsWindows() ? "install.bat" : "install.sh";
        f.SetPackage("1.0", HubFixture.Zip(("release/app/metadata.xml", HubFixture.Metadata),
            ($"release/app/{hook}", "echo generated > readme.txt\n")));
        await installer.RepairAsync(metadata with { CatalogKey = one.CatalogKey }, f.Source);
        Check(File.ReadAllText(f.Readme("1.0")).Trim() == "generated" && !Directory.Exists(Path.Combine(pin, "release")),
            "Wrapped metadata and its install hook did not run at the version root.");
        f.SetPackage("1.0", HubFixture.Zip(("broken/nested/metadata.xml", HubFixture.Metadata)));
        try { await installer.RepairAsync(metadata with { CatalogKey = one.CatalogKey }, f.Source); }
        catch (InvalidDataException)
        {
            Check(File.ReadAllText(f.Readme("1.0")).Trim() == "generated" && File.ReadAllText(aliasTarget) == "2.0" &&
                installer.ListInstalled(f.Root).Count == 2, "Rollback lost the old payload or marker.");
            return;
        }
        throw new Exception("Committed a wrapped package without its launch file.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }
}
