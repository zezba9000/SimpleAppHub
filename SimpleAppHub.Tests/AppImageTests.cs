using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class AppImageTests
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("SimpleAppHub-AppImage-").FullName;
        try { await LifecycleAsync(root); }
        finally { Directory.Delete(root, true); }
    }

    private static async Task LifecycleAsync(string root)
    {
        // ELF identification bytes from Krita 6.0.5 x86_64; the rest is inert fixture data.
        byte[] image = [.. Convert.FromHexString("7F454C46020101004149020000000000"), .. new byte[128], 0xFE];
        var source = new ImageSource(image);
        const string fileName = "krita-6.0.5-x86_64.AppImage";
        var uri = new Uri("https://fixtures.invalid/" + fileName);
        var app = new AppInfo("krita", "Krita", "KDE", "Art", "Paint", uri);
        var package = new AppPackage(fileName, uri, null) { ArchiveFormat = PortableArchiveFormat.AppImage, PortableLaunchPath = fileName };
        var request = new InstallRequest(app, new AppVersion("6.0.5", ReleaseChannel.Release, [package]), package, root) { CatalogKey = "fixture:krita" };
        var installer = new AppInstaller();
        await RejectAsync<InvalidDataException>(() => installer.InstallAsync(request, new ImageSource("<html>Mirror is temporarily unavailable.</html>"u8.ToArray())));
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(root, app.Name)).Any(), "Invalid AppImage left a staged or installed file.");
        var installed = await installer.InstallAsync(request, source);
        var dir = Path.Combine(root, app.Name, request.Version.Version);
        Check(installed.LaunchFile == Path.Combine(dir, fileName) && File.ReadAllBytes(installed.LaunchFile).SequenceEqual(image),
            "The original AppImage was not installed at the requested filename.");
        Check(Directory.GetFileSystemEntries(dir).Length == 2, "Expected only the AppImage and the install marker.");
        if (!OperatingSystem.IsWindows())
            Check(File.GetUnixFileMode(installed.LaunchFile).HasFlag(UnixFileMode.UserExecute), "AppImage is not executable by its owner.");
        installer = new AppInstaller();
        Check(installer.ListInstalled(root).Single() == installed && installed.CatalogKey == request.CatalogKey, "AppImage ownership did not round-trip.");
        await RejectAsync<IOException>(() => installer.InstallAsync(request, source));
        await RejectAsync<InvalidDataException>(() => installer.RepairAsync(request with { CatalogKey = "elsewhere" }, source));
        foreach (var name in new string?[] { null, "", ".secret.AppImage", ".SimpleAppHub-install.json", ".simpleapphub-work.AppImage",
            "metadata.xml", "uninstall.sh", "../a.AppImage", "/a.AppImage", "a\\b.AppImage", "a/b.AppImage", "CON.AppImage", "x:y.AppImage" })
            await RejectAsync<InvalidDataException>(() => installer.RepairAsync(request with { Package = package with { PortableLaunchPath = name } }, source));

        foreach (byte[] bad in new byte[][] {
            image[..10], [0, .. image[1..]], [.. image[..8], 0, .. image[9..]], [.. image[..10], 3, .. image[11..]] })
            await RejectAsync<InvalidDataException>(() => installer.RepairAsync(request, new ImageSource(bad)));
        using (var cancellation = new CancellationTokenSource())
            await RejectAsync<OperationCanceledException>(() => installer.RepairAsync(request, new ImageSource(image, cancellation), cancellation.Token));
        Check(File.ReadAllBytes(installed.LaunchFile).SequenceEqual(image), "Failed AppImage repair altered the installed bytes.");
        Check(Directory.GetDirectories(Path.Combine(root, app.Name)).SequenceEqual([dir]), "Failed AppImage repair left staging data.");

        var next = request with { Version = request.Version with { Version = "6.0.6" } };
        var other = await installer.UpdateAsync(next, source);
        File.Delete(installed.LaunchFile);
        Check(installer.ListInstalled(root).Contains(installed), "The missing AppImage was no longer repairable.");
        byte[] replacement = [.. image[..10], 1, .. image[11..], 0xAA]; // Type 1 shares the same staging rules.
        await installer.RepairAsync(request, new ImageSource(replacement));
        Check(File.ReadAllBytes(installed.LaunchFile).SequenceEqual(replacement), "Repair did not restore the AppImage.");

        // Simulate a stray hook added after installation. Even a restarted host must skip it.
        bool windows = OperatingSystem.IsWindows();
        File.WriteAllText(Path.Combine(dir, windows ? "uninstall.bat" : "uninstall.sh"), windows ? "@exit /b 71" : "exit 71");
        installer = new AppInstaller();
        await installer.UninstallAsync(installer.ListInstalled(root).Single(i => i.Version == installed.Version));
        Check(installer.ListInstalled(root).Single() == other && File.ReadAllBytes(other.LaunchFile).SequenceEqual(image),
            "AppImage uninstall affected the side-by-side installation.");
        await installer.UninstallAsync(other);
        Check(!Directory.EnumerateFileSystemEntries(Path.Combine(root, app.Name)).Any(), "AppImage uninstall left staged or installed files.");
    }

    private sealed class ImageSource(byte[] image, CancellationTokenSource? cancellation = null) : IAppSourcePlugin
    {
        public string Id => "fixture";
        public string Name => Id;
        public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken token) => throw new NotSupportedException();
        public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken token) => Task.FromResult<Stream>(new Download(image, cancellation));
    }

    // Non-seekable short reads exercise header detection and cancellation during the copy.
    private sealed class Download(byte[] bytes, CancellationTokenSource? cancellation) : Stream
    {
        private int offset;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (offset >= 32) cancellation?.Cancel();
            token.ThrowIfCancellationRequested();
            int count = Math.Min(5, Math.Min(bytes.Length - offset, buffer.Length));
            bytes.AsMemory(offset, count).CopyTo(buffer);
            offset += count;
            return ValueTask.FromResult(count);
        }

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task RejectAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
