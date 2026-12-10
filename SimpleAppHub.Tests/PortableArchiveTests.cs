using System.ComponentModel;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class PortableArchiveTests
{
    public static async Task RunAsync()
    {
        using var fixture = new HubFixture();
        await ZipLifecycleAsync(fixture);
        await OldMarkerAsync(fixture);
        await TarEntriesAsync(fixture);
        await TarXzLifecycleAsync(fixture);
    }

    private static async Task ZipLifecycleAsync(HubFixture f)
    {
        var installer = new AppInstaller();
        const string launch = "dist/blender-4.5.0-windows-x64/blender.exe";
        var old = Package(await f.RequestAsync("1.0"), launch);
        var next = Package(await f.RequestAsync("2.0"), launch.Replace("4.5.0", "4.5.1"));
        // A hook invocation is a test failure on either OS, including after rediscovery.
        static byte[] Payload(string path, string value, bool rootHooks = false)
        {
            string prefix = rootHooks ? "" : path[..(path.LastIndexOf('/') + 1)];
            return HubFixture.Zip((path, value), (prefix + "install.bat", "@exit /b 71"), (prefix + "repair.bat", "@exit /b 71"),
                (prefix + "uninstall.bat", "@exit /b 71"), (prefix + "install.sh", "exit 71"),
                (prefix + "repair.sh", "exit 71"), (prefix + "uninstall.sh", "exit 71"));
        }
        f.SetPackage("1.0", Payload(launch, "original"));
        var installed = await installer.InstallAsync(old, f.Source);
        var expected = Path.Combine(f.VersionDirectory("1.0"), "blender.exe");
        Check(installed.LaunchFile == expected && File.ReadAllText(expected) == "original", "Wrong upstream ZIP launch target.");
        using (var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.VersionDirectory("1.0"), InstallerFiles.Marker))))
            Check(marker.RootElement.GetProperty("Launch").GetString() == "blender.exe", "Marker kept a removed ZIP wrapper.");
        var nextLaunch = next.Package.PortableLaunchPath!;
        f.SetPackage("2.0", Payload(nextLaunch, "updated", rootHooks: true));
        var updated = await installer.UpdateAsync(next, f.Source);
        Check(updated.LaunchFile == Path.Combine(f.VersionDirectory("2.0"), nextLaunch.Replace('/', Path.DirectorySeparatorChar)),
            "Root-level sibling files must keep the original nested ZIP layout.");
        Check(installer.ListInstalled(f.Root).Count == 2, "Side-by-side ZIP update lost an installation.");

        foreach (var invalid in new[] { "../other", "/absolute", "C:\\file", ".simpleapphub-install.json", "", "missing", "dist", "blender.exe" })
            await RejectAsync(() => installer.RepairAsync(Package(old, invalid), f.Source));
        f.SetPackage("1.0", HubFixture.Zip((launch, "replacement"), ("../outside", "invalid entry")));
        await RejectAsync(() => installer.RepairAsync(old, f.Source));
        Check(File.ReadAllText(expected) == "original", "Invalid archive or launch path replaced a working installation.");
        await RejectAsync(() => installer.RepairAsync(Package(old, null, PortableArchiveFormat.TarXz), f.Source));
        await RejectAsync(() => installer.RepairAsync(Package(old, launch, (PortableArchiveFormat)999), f.Source));

        f.SetPackage("1.0", Payload(launch, "repaired"));
        File.Delete(expected);
        await installer.RepairAsync(old, f.Source);
        var restarted = new AppInstaller();
        var found = restarted.ListInstalled(f.Root).OrderBy(a => a.Version).ToArray();
        Check(found.Length == 2 && found[0].LaunchFile == expected && File.ReadAllText(expected) == "repaired", "ZIP repair or rediscovery failed.");
        await restarted.UninstallAsync(found[0]);
        Check(File.ReadAllText(found[1].LaunchFile) == "updated", "Uninstall affected another upstream version.");
        await restarted.UninstallAsync(found[1]);
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(f.Root, old.App.Name)).Any(), "ZIP operations left an install or work directory.");
    }

    private static async Task OldMarkerAsync(HubFixture f)
    {
        var dir = f.VersionDirectory("1.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(f.Readme("1.0"), "from an older hub");
        File.WriteAllText(Path.Combine(dir, ".simpleapphub-install.json"),
            JsonSerializer.Serialize(new { AppId = "demo", Name = "Demo", Version = "1.0", Launch = "readme.txt" }));
        File.WriteAllText(Path.Combine(dir, OperatingSystem.IsWindows() ? "uninstall.bat" : "uninstall.sh"),
            OperatingSystem.IsWindows() ? "@exit /b 71" : "exit 71");
        var installer = new AppInstaller();
        var app = installer.ListInstalled(f.Root).Single();
        try { await installer.UninstallAsync(app); }
        catch (IOException ex) when (ex.Message.Contains("71", StringComparison.Ordinal))
        {
            Directory.Delete(dir, true);
            return;
        }
        throw new InvalidOperationException("An older installation marker no longer allowed its uninstall hook.");
    }

    private static async Task TarEntriesAsync(HubFixture f)
    {
        string NewStage() => Directory.CreateDirectory(Path.Combine(f.DirectoryPath, Guid.NewGuid().ToString("N"))).FullName;
        static GnuTarEntry FileEntry(string name) => new(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes("library")),
            Mode = (UnixFileMode)0x1e9 // 0751
        };
        static GnuTarEntry Link(string name, string target, bool hard = false) =>
            new(hard ? TarEntryType.HardLink : TarEntryType.SymbolicLink, name) { LinkName = target };
        static async Task Extract(string stage, params TarEntry[] entries)
        {
            using var tar = new MemoryStream();
            using (var writer = new TarWriter(tar, leaveOpen: true))
                foreach (var entry in entries) writer.WriteEntry(entry);
            tar.Position = 0;
            await TarXzArchive.ExtractTarAsync(tar, stage, CancellationToken.None);
        }

        var stage = NewStage();
        var links = new List<TarEntry> {
            Link("./blender/bin/alias", "../lib/blender.so"), Link("blender/lib/blender.so", "blender/lib/blender.so.1", hard: true),
            FileEntry("blender/lib/blender.so.1")
        };
        if (OperatingSystem.IsLinux())
        {
            links.Add(Link("blender/libs", "lib"));
            links.Add(Link("blender/from-dir-link", "libs/blender.so"));
        }
        await Extract(stage, links.ToArray());
        var alias = Path.Combine(stage, "blender", "bin", "alias");
        Check(File.ReadAllText(alias) == "library" && new FileInfo(alias).LinkTarget == null, "Forward tar aliases were not materialized.");
        if (!OperatingSystem.IsWindows())
            Check(File.GetUnixFileMode(alias) == (UnixFileMode)0x1e9, "Tar executable permissions were lost.");
        if (OperatingSystem.IsLinux())
            Check(File.ReadAllText(Path.Combine(stage, "blender", "libs", "blender.so")) == "library" &&
                  File.ReadAllText(Path.Combine(stage, "blender", "from-dir-link")) == "library", "Directory alias resolution failed.");

        foreach (var invalid in new TarEntry[][] {
            [FileEntry("../outside")], [FileEntry(".simpleapphub-install.json")], [Link("a", "../outside")],
            [Link("a", "/absolute")], [Link("a", "missing")], [Link("a", "b"), Link("b", "a")],
            [Link("a", "../outside", hard: true)], [Link("a", "b"), FileEntry("a/file"), FileEntry("b")],
            [new GnuTarEntry(TarEntryType.Fifo, "pipe")]
        })
            await RejectAsync(() => Extract(NewStage(), invalid));
        Check(!File.Exists(Path.Combine(f.DirectoryPath, "outside")), "Tar extraction wrote outside the stage.");
    }

    private static async Task TarXzLifecycleAsync(HubFixture f)
    {
        // GNU tar compressed with XZ. Blender-style root, a 0555 bin directory, forward
        // hard link to a 0751 binary and a relative symbolic entry for the launcher.
        // install.sh and uninstall.sh beside the launcher exit 71 if invoked.
        var archive = Convert.FromBase64String(
            "/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4Cf/AOxdADEbCNQvSt0p2hJd9T2r/RLjuxBHj75Qo41QziZaSpIi4bK+cZ8eXtbn3EOCYScNAVlL5WDJb/sR03sWRQOWlgJFMMruq11bZpnWBbBr5KeTGN0gimhNZ+OD3PNIOoihtVrxScRkecZg+OajCEujWGitWmXkOI1/INwp/sA80kAPK9jsOAYTrr35rg0PlIUkFk1oY0+neyk9kvsK+kAEFp1IPyPKE1Ancvmna7pLa67HMqkMBdSF8oG0iAvX8rWLULr6dtPJVA8njPY7Y0dZOVIZ+7xnj5BGVjyCEz+pFDB8kHAqwnln452bdiYAAAeVf7NKwgM8AAGIAoBQAACDiZPKscRn+wIAAAAABFla");
        var request = Package(await f.RequestAsync("1.0"), "blender-4.5.0-linux-x64/blender", PortableArchiveFormat.TarXz);
        f.SetPackage("1.0", archive);
        var installer = new AppInstaller();
        InstalledApp app;
        try { app = await installer.InstallAsync(request, f.Source); }
        catch (IOException ex) when (!OperatingSystem.IsLinux() && ex.InnerException is Win32Exception { NativeErrorCode: 2 })
        {
            Check(installer.ListInstalled(f.Root).Count == 0, "Missing decompressor left an installation.");
            Console.WriteLine("SKIP: full tar.xz lifecycle (xz not installed on this host); raw tar checks ran.");
            return;
        }
        var dir = f.VersionDirectory("1.0");
        Check(app.LaunchFile == Path.Combine(dir, "blender") && File.ReadAllText(app.LaunchFile) == "portable binary" &&
            File.ReadAllText(Path.Combine(dir, "bin", "alias")) == "portable binary", "Wrong promoted tar.xz launcher or alias.");
        if (!OperatingSystem.IsWindows())
        {
            Check(File.GetUnixFileMode(app.LaunchFile) == (UnixFileMode)0x1e9, "tar.xz launch lost its executable permissions.");
            Check(File.GetUnixFileMode(Path.Combine(dir, "bin")) == (UnixFileMode)0x16d,
                "tar.xz did not preserve the directory mode.");
        }
        var corrupt = archive[..^8]; // tar payload can decode completely, but xz cannot verify its footer.
        f.SetPackage("1.0", corrupt);
        await RejectAsync(() => installer.RepairAsync(request, f.Source));
        Check(File.ReadAllText(app.LaunchFile) == "portable binary", "Failed tar.xz repair replaced the previous version.");
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await installer.RepairAsync(request, new InterruptedDownload(archive, cancellation), cancellation.Token);
                throw new InvalidOperationException("Cancelled portable repair succeeded.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        Check(File.ReadAllText(app.LaunchFile) == "portable binary", "Cancelled repair replaced the previous version.");
        f.SetPackage("1.0", archive);
        await installer.RepairAsync(request, f.Source);
        await new AppInstaller().UninstallAsync(installer.ListInstalled(f.Root).Single());
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(f.Root, request.App.Name)).Any(), "tar.xz install or work directory left behind.");
    }

    private static InstallRequest Package(InstallRequest request, string? launch, PortableArchiveFormat format = PortableArchiveFormat.Zip) =>
        request with { Package = request.Package with { PortableLaunchPath = launch, ArchiveFormat = format } };

    private sealed class InterruptedDownload(byte[] archive, CancellationTokenSource cancellation) : IAppSourcePlugin
    {
        public string Id => "interrupted";
        public string Name => Id;
        public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken token) => throw new NotSupportedException();
        public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken token) => Task.FromResult<Stream>(new PartialStream(archive, cancellation));

        private sealed class PartialStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream
        {
            public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken token)
            {
                await destination.WriteAsync(bytes.AsMemory(0, bytes.Length / 2), token);
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
        }
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return; }
        throw new InvalidOperationException("An invalid portable package was accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
