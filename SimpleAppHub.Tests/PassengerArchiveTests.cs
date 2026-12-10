using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Tests;

internal static class PassengerArchiveTests
{
    private const string LinuxLaunch = "passenger/passenger";
    private const string MacBundle = "Passenger/Passenger.app";
    private const string MacLaunch = MacBundle + "/Contents/MacOS/Passenger";
    private const UnixFileMode Executable = (UnixFileMode)0x1ed; // 0755

    public static async Task RunAsync()
    {
        using var fixture = new HubFixture();
        await LinuxTarAsync(fixture);
        await MacBundleAsync(fixture);
    }

    private static async Task LinuxTarAsync(HubFixture f)
    {
        var installer = f.NewInstaller();
        var original = await f.RequestAsync("1.0");
        InstallRequest Request(string? launch) => original with
        {
            Package = original.Package with { ArchiveFormat = PortableArchiveFormat.TarGz, PortableLaunchPath = launch }
        };
        var request = Request(LinuxLaunch);
        byte[] archive = TarGz("launcher");
        f.SetPackage("1.0", archive);
        var filesOnly = await installer.InstallAsync(Request(null), f.Source);
        Check(filesOnly.LaunchFile == "" && filesOnly.MenuWarning != null, "Guessed a launcher for a files-only tar.gz.");
        await installer.UninstallAsync(filesOnly);
        f.SetPackage("1.0", TarGz("launcher", manifest: "<metadata><launch>app/Passenger</launch></metadata>"));
        var manifestOnly = await installer.InstallAsync(Request(null), f.Source);
        Check(File.ReadAllText(manifestOnly.LaunchFile) == "native fixture", "A manifest-only tar.gz did not use the declared launcher.");
        await installer.UninstallAsync(manifestOnly);
        f.SetPackage("1.0", archive);
        var installed = await installer.InstallAsync(request, new DownloadSource(f.Source, archive));
        var dir = f.VersionDirectory("1.0");
        Check(installed.LaunchFile == Path.Combine(dir, "passenger") && File.ReadAllText(installed.LaunchFile) == "launcher" &&
              File.ReadAllText(Path.Combine(dir, "app", "Passenger")) == "native fixture", "Wrong promoted Linux package layout.");
        if (!OperatingSystem.IsWindows())
        {
            Check(File.GetUnixFileMode(installed.LaunchFile) == Executable, "Lost the launcher's executable mode.");
            Check(File.GetUnixFileMode(Path.Combine(dir, "app")) == (UnixFileMode)0x169,
                "Lost read-only tar directory permissions."); // 0551
        }

        foreach (var target in new[] { "../other", "passenger", "missing" })
            await RejectAsync(() => installer.RepairAsync(Request(target), f.Source));
        var badCrc = (byte[])archive.Clone();
        badCrc[^8] ^= 1;
        foreach (var invalid in new[] { badCrc, archive[..^1], archive[..^8], "not gzip"u8.ToArray(),
                     TarGz("replacement", ".simpleapphub-install.json") })
        {
            f.SetPackage("1.0", invalid);
            await RejectAsync(() => installer.RepairAsync(request, f.Source));
            Check(File.ReadAllText(installed.LaunchFile) == "launcher", "Failed tar.gz repair replaced the launcher.");
        }
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await installer.RepairAsync(request, new DownloadSource(f.Source, archive, cancellation), cancellation.Token);
                throw new InvalidOperationException("Canceled download completed a tar.gz repair.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        Check(File.ReadAllText(installed.LaunchFile) == "launcher", "Canceled tar.gz repair changed the installation.");
        f.SetPackage("1.0", TarGz("repaired"));
        await installer.RepairAsync(request, f.Source);
        var restarted = f.NewInstaller();
        var found = restarted.ListInstalled(f.Root).Single();
        Check(found == installed && File.ReadAllText(found.LaunchFile) == "repaired", "Tar.gz repair/rediscovery failed.");
        await restarted.UninstallAsync(found);
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(f.Root, request.App.Name)).Any(),
            "Tar.gz lifecycle left an installed version or work directory.");
    }

    private static async Task MacBundleAsync(HubFixture f)
    {
        var installer = f.NewInstaller();
        var ordinary = await f.RequestAsync("1.0");
        var portable = ordinary with { Package = ordinary.Package with { PortableLaunchPath = MacLaunch } };
        f.SetPackage("1.0", MacZip()); // Passenger.app is the only item inside the outer wrapper.
        var installed = await installer.InstallAsync(portable, f.Source);
        var dir = f.VersionDirectory("1.0");
        Check(installed.LaunchFile == Path.Combine(dir, "Passenger.app", "Contents", "MacOS", "Passenger") &&
              File.ReadAllText(installed.LaunchFile) == "Mach-O fixture", "Expected the executable inside Passenger.app.");
        if (!OperatingSystem.IsWindows())
            Check(File.GetUnixFileMode(installed.LaunchFile) == Executable, "Lost the macOS launcher's mode.");
        await RejectAsync(() => installer.RepairAsync(portable with
            { Package = portable.Package with { PortableLaunchPath = MacBundle } }, f.Source));
        f.SetPackage("1.0", MacZip(hooks: true));
        await installer.RepairAsync(portable, f.Source);
        var found = f.NewInstaller().ListInstalled(f.Root).Single();
        Check(found == installed && File.Exists(found.LaunchFile), "Repair or rediscovery changed the bundle launch path.");
        await installer.UninstallAsync(found);
        // The published bundles have regular files and directories only. Neither
        // portable nor metadata-based ZIPs need an exception for symbolic links.
        f.SetPackage("1.0", MacZip(link: true));
        await RejectAsync(() => installer.InstallAsync(portable, f.Source));
        await RejectAsync(() => installer.InstallAsync(ordinary, f.Source));
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(f.Root, ordinary.App.Name)).Any(),
            "Bundle lifecycle left an install or work directory.");
    }

    private static byte[] TarGz(string launchText, string? extra = null, string? manifest = null)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip))
        {
            writer.WriteEntry(new GnuTarEntry(TarEntryType.Directory, "passenger/") { Mode = (UnixFileMode)0x169 });
            writer.WriteEntry(new GnuTarEntry(TarEntryType.Directory, "passenger/app/") { Mode = (UnixFileMode)0x169 });
            Write(LinuxLaunch, launchText, Executable);
            Write("passenger/app/Passenger", "native fixture", Executable);
            foreach (var (name, body) in Hooks()) Write("passenger/" + name, body, Executable);
            if (manifest != null) Write("passenger/metadata.xml", manifest, (UnixFileMode)0x1a4);
            if (extra != null) Write(extra, "invalid", Executable);

            void Write(string name, string body, UnixFileMode mode)
            {
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(body));
                writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, name) { Mode = mode, DataStream = data });
            }
        }
        return buffer.ToArray();
    }

    private static byte[] MacZip(bool link = false, bool hooks = false)
    {
        // v0.5.2 macOS ZIPs: file type + Unix mode in the high word, 0x4000
        // in the low word even on regular files. AppleDouble entries are files.
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(MacBundle + "/Contents/MacOS/", 0x41ed4000, "");
            Write(MacLaunch, 0x81ed4000, "Mach-O fixture");
            Write(MacBundle + "/Contents/MacOS/._Passenger", 0x81a44000, "sidecar");
            if (link)
            {
                Write("metadata.xml", 0x81a44000, $"<metadata><launch>{MacLaunch}</launch></metadata>");
                Write("alias", 0xa1ff4000, MacLaunch);
            }
            if (hooks)
                foreach (var (name, body) in Hooks()) Write("Passenger/" + name, 0x81ed4000, body);

            void Write(string path, uint attributes, string contents)
            {
                var entry = zip.CreateEntry(path);
                entry.ExternalAttributes = unchecked((int)attributes);
                using var data = entry.Open();
                data.Write(Encoding.UTF8.GetBytes(contents));
            }
        }
        return buffer.ToArray();
    }

    private static IEnumerable<(string, string)> Hooks() =>
        new[] { "install", "repair", "uninstall" }.SelectMany(action =>
            new[] { (action + ".bat", "@exit /b 71"), (action + ".sh", "exit 71") });

    // Replace only the download stream, keeping the real fixture source's identity and menu policy.
    private sealed class DownloadSource(IAppSourcePlugin source, byte[] bytes, CancellationTokenSource? interruption = null) : IAppSourcePlugin
    {
        public string Id => source.Id;
        public string Name => source.Name;
        public AppMenuPolicy MenuPolicy => source.MenuPolicy;
        public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken token) => throw new NotSupportedException();
        public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken token) =>
            Task.FromResult<Stream>(new Download(bytes, interruption));

        private sealed class Download(byte[] data, CancellationTokenSource? interruption) : MemoryStream(data)
        {
            public override bool CanSeek => false;
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken token)
            {
                if (interruption == null) { await base.CopyToAsync(destination, bufferSize, token); return; }
                var prefix = new byte[16];
                int count = Read(prefix);
                await destination.WriteAsync(prefix.AsMemory(0, count), token);
                interruption.Cancel();
                token.ThrowIfCancellationRequested();
            }
        }
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return; }
        throw new InvalidOperationException("The installer accepted an invalid Passenger archive or launch path.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
