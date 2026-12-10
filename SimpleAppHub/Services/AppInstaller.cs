using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SimpleAppHub.Plugin;
using static SimpleAppHub.Services.InstallerFiles;

namespace SimpleAppHub.Services;

public sealed class AppInstaller : IAppInstaller
{
    // Missing SkipPackageHooks denotes a legacy, metadata-based installation.
    // Missing TrackedChannel denotes a pinned installation, even in a folder literally named "latest".
    private sealed record Ownership(string AppId, string Name, string Version, string Launch, string? CatalogKey = null,
        bool SkipPackageHooks = false, ReleaseChannel? TrackedChannel = null, string? PackageKey = null,
        string? SourceId = null, string? PackageFileName = null, bool UniquePackageKey = false);
    private enum Change { Install, Repair, UpdateLatest }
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
                        var owner = ReadOwner(dir, name, Component(Path.GetFileName(dir)));
                        result.Add(Describe(root, dir, owner));
                    }
                    catch (Exception ex) when (Unreadable(ex)) { }
                }
            }
            catch (Exception ex) when (Unreadable(ex)) { }
        }
        return result;
    }

    public Task<InstalledApp> InstallAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default) =>
        PutAsync(request, source, Change.Install, cancellationToken);

    public Task<InstalledApp> UpdateAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default) =>
        PutAsync(request, source, request.TrackLatest ? Change.UpdateLatest : Change.Install, cancellationToken);

    public async Task RepairAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default) =>
        await PutAsync(request, source, Change.Repair, cancellationToken);

    private static async Task<InstalledApp> PutAsync(InstallRequest request, IAppSourcePlugin source, Change change, CancellationToken token)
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
        var version = Component(request.Version.Version);
        ReleaseChannel? channel = request.TrackLatest ? request.Version.Channel : null;
        var folder = channel is { } c ? InstalledApp.LatestFolder(c) : version;
        var dir = Path.Combine(parent, folder);
        var sameTarget = request.TrackLatest ? request.Version.Packages.Where(p => p.UpdateKey == request.Package.UpdateKey).ToArray() : [];
        var uniqueFileName = sameTarget.Count(p => p.FileName == request.Package.FileName) == 1
            ? request.Package.FileName : null;
        await Changes.WaitAsync(token);
        try
        {
            var previous = CheckDestination();
            if (change == Change.UpdateLatest && previous!.Version == version)
                return Describe(root, dir, previous);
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
                // Catalog launch paths refer to the unmodified archive. Move just the
                // payload into the live slot, recording the launch path relative to that slot.
                var archiveLaunch = portableLaunch == null ? null : RequireLaunchFile(stage, portableLaunch);
                stage = PayloadRoot(stage, token);
                if (archiveLaunch != null) portableLaunch = RelativePath(Path.GetRelativePath(stage, archiveLaunch));
                else _ = ReadLaunch(stage); // Metadata and hooks are relative to the payload root.
                token.ThrowIfCancellationRequested();
                if (CheckDestination() != previous)
                    throw new IOException($"The installation at '{dir}' changed during the download.");
                if (previous != null)
                {
                    Directory.Move(dir, backup);
                    restoreBackup = true;
                }

                bool placed = false;
                try
                {
                    Directory.Move(stage, dir);
                    placed = true;
                    if (portableLaunch == null && (change != Change.Repair || !await RunScriptAsync(dir, "repair", token)))
                        await RunScriptAsync(dir, "install", token);
                    var relative = portableLaunch ?? ReadLaunch(dir);
                    RequireLaunchFile(dir, relative);
                    var owner = new Ownership(request.App.Id, request.App.Name, version, relative, request.CatalogKey, portableLaunch != null,
                        channel, request.TrackLatest ? request.Package.UpdateKey : null, request.TrackLatest ? source.Id : null,
                        uniqueFileName, sameTarget.Length == 1);
                    var installed = Describe(root, dir, owner);
                    token.ThrowIfCancellationRequested();
                    // The marker is the commit point; archives aren't allowed to supply it.
                    using (var file = new FileStream(Path.Combine(dir, Marker), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        JsonSerializer.Serialize(file, owner);
                    restoreBackup = false;
                    return installed;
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

        Ownership? CheckDestination()
        {
            RejectLinks(dir);
            if (change == Change.Install)
            {
                if (Attributes(dir) != null) throw new IOException($"Installation destination already exists: '{dir}'.");
                return null;
            }

            var owner = ReadOwner(dir, request.App.Name, folder);
            // Pinned markers predating catalog keys remain repairable from a matching catalog.
            if (owner.AppId != request.App.Id || owner.TrackedChannel != channel ||
                ((request.TrackLatest || owner.CatalogKey != null) && owner.CatalogKey != request.CatalogKey) ||
                (change == Change.Repair && owner.Version != version))
                throw new InvalidDataException($"'{dir}' does not belong to this installation.");
            if (request.TrackLatest && (owner.SourceId != source.Id ||
                LatestPackages.Match(owner.PackageKey, owner.PackageFileName, owner.UniquePackageKey, request.Version) != request.Package))
                throw new InvalidDataException($"'{dir}' belongs to a different source or package target.");
            return owner;
        }
    }

    public async Task UninstallAsync(InstalledApp app, CancellationToken cancellationToken = default)
    {
        var parent = Path.Combine(NormalizeRoot(app.Root), Component(app.Name));
        var folder = Component(app.FolderName);
        var dir = Path.Combine(parent, folder);
        await Changes.WaitAsync(cancellationToken);
        try
        {
            var owner = ReadOwner(dir, app.Name, folder);
            if (owner.AppId != app.AppId || owner.Version != app.Version || owner.TrackedChannel != app.TrackedChannel ||
                owner.CatalogKey != app.CatalogKey || (app.IsLatest && owner.PackageKey != app.PackageKey))
                throw new InvalidDataException($"'{dir}' no longer belongs to this installation.");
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

    private static Ownership ReadOwner(string dir, string name, string folder)
    {
        string path = Path.Combine(dir, Marker);
        RejectLinks(path);
        using var file = File.OpenRead(path);
        var owner = JsonSerializer.Deserialize<Ownership>(file);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (owner == null || !string.Equals(owner.Name, name, comparison) ||
            string.IsNullOrWhiteSpace(owner.AppId) || string.IsNullOrWhiteSpace(owner.Launch) ||
            (owner.TrackedChannel is { } c && !Enum.IsDefined(c)))
            throw new InvalidDataException($"Invalid installation marker: '{path}'.");
        var version = Component(owner.Version);
        var expectedFolder = owner.TrackedChannel is { } channel ? InstalledApp.LatestFolder(channel) : version;
        if (!string.Equals(expectedFolder, folder, comparison))
            throw new InvalidDataException($"Installation marker does not belong in '{dir}'.");
        return owner;
    }

    private static InstalledApp Describe(string root, string dir, Ownership owner)
    {
        var launch = Path.Combine(dir, RelativePath(owner.Launch));
        RejectLinks(launch); // A missing executable is still an installed app that can be repaired.
        return new InstalledApp(owner.AppId, owner.Name, owner.Version, root, launch)
        {
            CatalogKey = owner.CatalogKey, TrackedChannel = owner.TrackedChannel, PackageKey = owner.PackageKey,
            PackageFileName = owner.PackageFileName, UniquePackageKey = owner.UniquePackageKey
        };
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
