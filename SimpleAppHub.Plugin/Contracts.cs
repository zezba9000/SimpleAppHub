namespace SimpleAppHub.Plugin;

public enum ReleaseChannel { Release, Beta, Alpha, Testing }

public sealed record AppInfo(string Id, string Name, string Publisher, string Category, string Description, Uri Repository);

public sealed record AppVersion(string Version, ReleaseChannel Channel, IReadOnlyList<AppPackage> Packages);

public sealed record AppPackage(string FileName, Uri DownloadUri, string? PlatformWarning);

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

public interface IAppSourcePlugin : IPlugin
{
    Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken cancellationToken = default);
    /// <summary>User-requested reload. Cached sources should check with their origin even if the cached data is fresh.</summary>
    Task<IReadOnlyList<AppInfo>> RefreshCatalogAsync(CancellationToken cancellationToken = default) => GetCatalogAsync(cancellationToken);
    /// <summary>Set when the last successful catalog load used a cached copy after a refresh failed.</summary>
    string? LastCacheWarning => null;
    /// <summary>Returns releases in catalog order, newest first.</summary>
    Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken cancellationToken = default);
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
