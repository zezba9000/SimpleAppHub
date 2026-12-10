namespace SimpleAppHub.Plugin;

public enum ReleaseChannel { Release, Beta, Alpha, Testing }

public sealed record AppInfo(string Id, string Name, string Publisher, string Category, string Description, Uri Repository)
{
    /// <summary>Optional public project homepage. Use an absolute HTTP(S) URL without credentials.</summary>
    public Uri? Website { get; init; }
    /// <summary>Optional direct artwork URL for sites that don't expose a usable favicon.</summary>
    public Uri? IconUrl { get; init; }
}

public sealed record AppVersion(string Version, ReleaseChannel Channel, IReadOnlyList<AppPackage> Packages);

public enum PortableArchiveFormat { Zip, TarXz, AppImage, TarGz }

/// <summary>How a source opts into per-user applications menu entries and selects their launch target.</summary>
public enum AppMenuPolicy
{
    None,
    /// <summary>For both in-app launch and menu entries, prefer the payload's valid metadata.xml launch target;
    /// otherwise use the exact portable launch path declared by the source. Never guess a target.</summary>
    ManifestOrCatalog,
    /// <summary>Use the installation's validated launch target, including for upstream portable packages.</summary>
    InstalledLauncher
}

public sealed record AppPackage(string FileName, Uri DownloadUri, string? PlatformWarning)
{
    /// <summary>Optional explicit package target, e.g. "Windows x64", when the filename does not identify it.</summary>
    public string? TargetLabel { get; init; }
    /// <summary>Optional stable identity for the same package target across releases of an app.</summary>
    public string? UpdateKey { get; init; }
    public string DisplayName => TargetLabel == null ? FileName : $"{TargetLabel} — {FileName}";
    /// <summary>For upstream portable packages: the source's archive-relative launch path (including wrappers).
    /// Mapped portable packages never run hooks, even when a manifest supplies a preferred launcher.
    /// For an AppImage, this is the single .AppImage filename under which the download is installed.</summary>
    public string? PortableLaunchPath { get; init; }
    public PortableArchiveFormat ArchiveFormat { get; init; } = PortableArchiveFormat.Zip;
}

public sealed record InstallRequest(AppInfo App, AppVersion Version, AppPackage Package, string Root)
{
    public string? CatalogKey { get; init; }
    /// <summary>Use the shared Latest folder for this channel instead of a folder named for this version.</summary>
    public bool TrackLatest { get; init; }
}

/// <summary>Root is the install location. LaunchFile is the resolved absolute path inside the version directory,
/// or the empty string for a files-only installation with no declared launcher.</summary>
public sealed record InstalledApp(string AppId, string Name, string Version, string Root, string LaunchFile)
{
    public string? CatalogKey { get; init; }
    /// <summary>A non-fatal reason the package did not receive an application menu entry.</summary>
    public string? MenuWarning { get; init; }
    public ReleaseChannel? TrackedChannel { get; init; }
    public string? PackageKey { get; init; }
    /// <summary>Used to distinguish packages without a unique UpdateKey in a tracked installation.</summary>
    public string? PackageFileName { get; init; }
    public bool UniquePackageKey { get; init; }
    public bool CanLaunch => File.Exists(LaunchFile);
    public bool IsLatest => TrackedChannel.HasValue;
    public string FolderName => TrackedChannel is { } channel ? LatestFolder(channel) : Version;

    public static string LatestFolder(ReleaseChannel channel) => channel switch
    {
        ReleaseChannel.Release => "latest",
        ReleaseChannel.Beta => "latest-beta",
        ReleaseChannel.Alpha => "latest-alpha",
        ReleaseChannel.Testing => "latest-testing",
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };
}

public interface IPlugin
{
    string Id { get; }
    string Name { get; }
}

/// <summary>A text field rendered on this plugin's settings page. Keys are stable across releases.</summary>
public sealed record PluginSetting(string Key, string Label, string DefaultValue = "", string? Description = null);

/// <summary>Optional. The hub stores values per plugin ID and supplies them before loading its catalog and on Save.</summary>
public interface IPluginSettings
{
    IReadOnlyList<PluginSetting> Settings { get; }
    void ApplySettings(IReadOnlyDictionary<string, string> values);
}

/// <summary>Optional replacement for the generated fields. For the desktop host return an Avalonia Control.
/// Edit the supplied draft, not live settings: the host applies and persists it when the user chooses Save.</summary>
public interface IPluginSettingsPage<out TView> : IPluginSettings where TView : class
{
    TView CreateSettingsPage(IDictionary<string, string> draft);
}

public interface IAppSourcePlugin : IPlugin
{
    /// <summary>Source policy for launch target selection and per-user menu entries. Defaults to no menu entry.</summary>
    AppMenuPolicy MenuPolicy => AppMenuPolicy.None;
    Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken cancellationToken = default);
    /// <summary>User-requested reload. Cached sources should check with their origin even if the cached data is fresh.</summary>
    Task<IReadOnlyList<AppInfo>> RefreshCatalogAsync(CancellationToken cancellationToken = default) => GetCatalogAsync(cancellationToken);
    /// <summary>Set when the last successful catalog load used a cached copy after a refresh failed.</summary>
    string? LastCacheWarning => null;
    /// <summary>Returns releases in catalog order, newest first.</summary>
    Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken cancellationToken = default);
    /// <summary>Sources with separate channel feeds may fetch just the channel requested by the user.</summary>
    async Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, ReleaseChannel channel, CancellationToken cancellationToken = default) =>
        (await GetVersionsAsync(app, cancellationToken).ConfigureAwait(false)).Where(v => v.Channel == channel).ToArray();
    /// <summary>The caller owns the returned stream.</summary>
    Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken cancellationToken = default);
}

public interface IAppInstaller
{
    IReadOnlyList<InstalledApp> ListInstalled(string root);
    Task<InstalledApp> InstallAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default);
    /// <summary>Installs a pinned version side by side, or replaces an existing Latest installation for the requested channel.</summary>
    Task<InstalledApp> UpdateAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default);
    Task RepairAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default);
    Task UninstallAsync(InstalledApp app, CancellationToken cancellationToken = default);
}
