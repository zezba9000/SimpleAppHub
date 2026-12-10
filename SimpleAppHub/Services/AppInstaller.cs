using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SimpleAppHub.Plugin;
using static SimpleAppHub.Services.InstallerFiles;

namespace SimpleAppHub.Services;

public sealed class AppInstaller : IAppInstaller
{
    // Missing SkipPackageHooks denotes a legacy, metadata-based installation.
    private sealed record Ownership(string AppId, string Name, string Version, string Launch, string? CatalogKey = null, bool SkipPackageHooks = false);
    private static readonly SemaphoreSlim Changes = new(1, 1);

    public IReadOnlyList<InstalledApp> ListInstalled(string root)
    {
        root = NormalizeRoot(root);
        RejectLinks(root);
        var result = new List<InstalledApp>();
        if (!Directory.Exists(root)) return result;
        foreach (var parent in Directory.EnumerateDirectories(root))
        {
            try
            {
                var name = Component(Path.GetFileName(parent));
                RejectLinks(parent);
                foreach (var dir in Directory.EnumerateDirectories(parent))
                {
                    try
                    {
                        var version = Component(Path.GetFileName(dir));
                        var owner = ReadOwner(dir, name, version);
                        var launch = Path.Combine(dir, RelativePath(owner.Launch));
                        RejectLinks(launch);
                        // A missing executable is still an installed app that can be repaired.
                        result.Add(new InstalledApp(owner.AppId, owner.Name, owner.Version, root, launch) { CatalogKey = owner.CatalogKey });
                    }
                    catch (Exception ex) when (Unreadable(ex)) { }
                }
            }
            catch (Exception ex) when (Unreadable(ex)) { }
        }
        return result;
    }

    public Task<InstalledApp> InstallAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default) =>
        PutAsync(request, source, false, cancellationToken);

    public Task<InstalledApp> UpdateAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default) =>
        InstallAsync(request, source, cancellationToken);

    public async Task RepairAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default) =>
        await PutAsync(request, source, true, cancellationToken);

    private static async Task<InstalledApp> PutAsync(InstallRequest request, IAppSourcePlugin source, bool repair, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.App.Id);
        var format = request.Package.ArchiveFormat;
        var path = request.Package.PortableLaunchPath;
        var portableLaunch = format switch
        {
            PortableArchiveFormat.Zip => path == null ? null : RelativePath(path),
            PortableArchiveFormat.TarXz => RelativePath(path ?? throw new InvalidDataException("A portable tar.xz package needs an explicit launch path.")),
            PortableArchiveFormat.TarGz => RelativePath(path ?? throw new InvalidDataException("A portable tar.gz package needs an explicit launch path.")),
            PortableArchiveFormat.AppImage => AppImageFileName(path),
            _ => throw new InvalidDataException($"Unsupported package format: {format}.")
        };
        var root = NormalizeRoot(request.Root);
        var parent = Path.Combine(root, Component(request.App.Name));
        var dir = Path.Combine(parent, Component(request.Version.Version));
        await Changes.WaitAsync(token);
        try
        {
            CheckDestination();
            Directory.CreateDirectory(parent);
            var work = NewWorkPath(parent);
            var stage = Path.Combine(work, "new");
            var backup = Path.Combine(work, "previous");
            bool restoreBackup = false;
            Directory.CreateDirectory(work);
            try
            {
                Directory.CreateDirectory(stage);
                await using (var stream = await source.OpenPackageAsync(request.Package, token))
                {
                    if (format == PortableArchiveFormat.AppImage)
                        await WriteAppImageAsync(stream, stage, portableLaunch!, token);
                    else if (format == PortableArchiveFormat.TarXz)
                        await TarXzArchive.ExtractAsync(stream, work, stage, token);
                    else if (format == PortableArchiveFormat.TarGz)
                        await TarGzArchive.ExtractAsync(stream, work, stage, token);
                    else
                        await ExtractZipAsync(stream, work, stage, portableLaunch != null, token);
                }
                if (portableLaunch != null) RequireLaunchFile(stage, portableLaunch);
                else _ = ReadLaunch(stage); // Legacy hooks may create the launch target.
                token.ThrowIfCancellationRequested();
                CheckDestination();
                if (repair)
                {
                    Directory.Move(dir, backup);
                    restoreBackup = true;
                }

                bool placed = false;
                try
                {
                    Directory.Move(stage, dir);
                    placed = true;
                    if (portableLaunch == null && (!repair || !await RunScriptAsync(dir, "repair", token)))
                        await RunScriptAsync(dir, "install", token);
                    var relative = portableLaunch ?? ReadLaunch(dir);
                    var launch = RequireLaunchFile(dir, relative);
                    token.ThrowIfCancellationRequested();
                    // The marker is the commit point; archives aren't allowed to supply it.
                    using (var file = new FileStream(Path.Combine(dir, Marker), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        JsonSerializer.Serialize(file, new Ownership(request.App.Id, request.App.Name, request.Version.Version, relative, request.CatalogKey, portableLaunch != null));
                    restoreBackup = false;
                    return new InstalledApp(request.App.Id, request.App.Name, request.Version.Version, root, launch) { CatalogKey = request.CatalogKey };
                }
                catch (Exception original)
                {
                    try
                    {
                        RejectLinks(parent);
                        RejectLinks(work);
                        if (placed && Attributes(dir) != null) Directory.Move(dir, stage);
                        if (restoreBackup)
                        {
                            Directory.Move(backup, dir);
                            restoreBackup = false;
                        }
                    }
                    catch (Exception rollback)
                    {
                        throw new IOException($"Could not roll back '{dir}'." +
                            (restoreBackup ? $" The previous installation is retained at '{backup}'." : ""),
                            new AggregateException(original, rollback));
                    }
                    throw;
                }
            }
            finally
            {
                if (!restoreBackup) CleanWork(work);
            }
        }
        finally { Changes.Release(); }

        void CheckDestination()
        {
            RejectLinks(dir);
            if (repair) RequireOwner(dir, request.App.Id, request.App.Name, request.Version.Version, request.CatalogKey);
            else if (Attributes(dir) != null) throw new IOException($"Installation destination already exists: '{dir}'.");
        }
    }

    public async Task UninstallAsync(InstalledApp app, CancellationToken cancellationToken = default)
    {
        var parent = Path.Combine(NormalizeRoot(app.Root), Component(app.Name));
        var dir = Path.Combine(parent, Component(app.Version));
        await Changes.WaitAsync(cancellationToken);
        try
        {
            var owner = RequireOwner(dir, app.AppId, app.Name, app.Version, app.CatalogKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (!owner.SkipPackageHooks) await RunScriptAsync(dir, "uninstall", cancellationToken);
            RejectLinks(dir);
            if (Attributes(dir) == null) return; // A scripted uninstaller can remove itself.
            var trash = NewWorkPath(parent);
            Directory.Move(dir, trash);
            CleanWork(trash);
        }
        finally { Changes.Release(); }
    }

    private static string NormalizeRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    private static string NewWorkPath(string parent) =>
        Path.Combine(parent, ReservedPrefix + Guid.NewGuid().ToString("N"));

    private static string RequireLaunchFile(string dir, string relative)
    {
        var launch = Path.Combine(dir, relative);
        RejectLinks(launch);
        if (!File.Exists(launch)) throw new InvalidDataException($"Launch file does not exist: '{relative}'.");
        return launch;
    }

    private static void CleanWork(string path)
    {
        try
        {
            RejectLinks(path);
            // Directory.Delete removes nested symlinks/junctions themselves, not their targets.
            try { Directory.Delete(path, recursive: true); }
            catch (UnauthorizedAccessException) when (!OperatingSystem.IsWindows())
            {
                // Upstream archives can contain read-only directories. Only relax modes
                // in the retired work tree, never follow directory links into live data.
                MakeDirectoriesRemovable(path);
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The transaction has already committed or rolled back. A locked file may
            // leave a hidden-from-discovery work directory, never a partial active install.
            Trace.TraceWarning($"Could not remove installer work directory '{path}': {ex.Message}");
        }
    }

    private static bool Unreadable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException;

    private static Ownership ReadOwner(string dir, string name, string version)
    {
        string path = Path.Combine(dir, Marker);
        RejectLinks(path);
        using var file = File.OpenRead(path);
        var owner = JsonSerializer.Deserialize<Ownership>(file);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (owner == null || !string.Equals(owner.Name, name, comparison) ||
            !string.Equals(owner.Version, version, comparison) || string.IsNullOrWhiteSpace(owner.AppId) ||
            string.IsNullOrWhiteSpace(owner.Launch))
            throw new InvalidDataException($"Invalid installation marker: '{path}'.");
        return owner;
    }

    private static Ownership RequireOwner(string dir, string appId, string name, string version, string? catalogKey)
    {
        var owner = ReadOwner(dir, name, version);
        if (owner.AppId != appId || (owner.CatalogKey is not null && owner.CatalogKey != catalogKey))
            throw new InvalidDataException($"'{dir}' belongs to a different app.");
        return owner;
    }

    private static async Task<bool> RunScriptAsync(string dir, string action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool windows = OperatingSystem.IsWindows();
        string script = action + (windows ? ".bat" : ".sh");
        string path = Path.Combine(dir, script);
        RejectLinks(path);
        if (!File.Exists(path)) return false;
        var start = new ProcessStartInfo
        {
            FileName = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (windows)
        {
            // cmd does not accept a UNC working directory. PUSHD establishes it using
            // a temporary drive. The path is data, never interpolated into shell code.
            start.Environment["SIMPLEAPPHUB_SCRIPT_DIR"] = dir;
            start.Arguments = "/d /e:on /v:off /c pushd \"%SIMPLEAPPHUB_SCRIPT_DIR%\" && .\\" + script;
        }
        else start.ArgumentList.Add("./" + script);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start '{script}'.");
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0) throw new IOException($"'{script}' exited with code {process.ExitCode}.");
        return true;
    }
}
