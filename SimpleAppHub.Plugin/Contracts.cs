namespace SimpleAppHub.Plugin;

public enum ReleaseChannel { Release, Beta, Alpha, Testing }

public sealed record AppInfo(string Id, string Name, string Publisher, string Category, string Description, Uri Repository);

public sealed record AppVersion(string Version, ReleaseChannel Channel, IReadOnlyList<AppPackage> Packages);

public enum PortableArchiveFormat { Zip, TarXz, AppImage, TarGz }

public sealed record AppPackage(string FileName, Uri DownloadUri, string? PlatformWarning)
{
    /// <summary>Optional explicit package target, e.g. "Windows x64", when the filename does not identify it.</summary>
    public string? TargetLabel { get; init; }
    public string DisplayName => TargetLabel == null ? FileName : $"{TargetLabel} — {FileName}";
    /// <summary>For upstream portable packages: launch this relative file instead of reading metadata.xml or running hooks.
    /// For an AppImage, this is the single .AppImage filename under which the download is installed.</summary>
    public string? PortableLaunchPath { get; init; }
    public PortableArchiveFormat ArchiveFormat { get; init; } = PortableArchiveFormat.Zip;
}

public sealed record InstallRequest(AppInfo App, AppVersion Version, AppPackage Package, string Root)
{
    public string? CatalogKey { get; init; }
}

/// <summary>Root is the install location; LaunchFile is the resolved absolute path inside the version directory.</summary>
public sealed record InstalledApp(string AppId, string Name, string Version, string Root, string LaunchFile)
{
    public string? CatalogKey { get; init; }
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
    /// <summary>Installs a newer version side by side; existing versions are retained.</summary>
    Task<InstalledApp> UpdateAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default);
    Task RepairAsync(InstallRequest request, IAppSourcePlugin source, CancellationToken cancellationToken = default);
    Task UninstallAsync(InstalledApp app, CancellationToken cancellationToken = default);
}
