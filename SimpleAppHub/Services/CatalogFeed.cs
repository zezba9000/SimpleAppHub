using System.Security.Cryptography;
using System.Text;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Services;

internal sealed class CatalogApp(AppInfo app, CatalogFeed feed)
{
    public AppInfo App { get; } = app;
    public CatalogFeed Feed { get; } = feed;
}

internal sealed class CatalogFeed(Uri address, IAppSourcePlugin source)
{
    public Uri Address { get; } = address;
    public IAppSourcePlugin Source { get; } = source;
    public bool IsSample => HubSettings.SameCatalog(Address, HubSettings.SampleCatalog);
    public string Label => IsSample ? "Bundled sample" : Address.IsFile ? Address.LocalPath : Address.AbsoluteUri;
    public IReadOnlyList<CatalogApp> Apps { get; private set; } = [];

    // Sample installs survive moving the hub. User catalog keys distinguish overlapping
    // app IDs without writing private catalog URLs into shared installation folders.
    public string Key { get; } = HubSettings.SameCatalog(address, HubSettings.SampleCatalog) ? "sample" :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.IsFile && OperatingSystem.IsWindows()
            ? address.LocalPath.ToUpperInvariant() : address.AbsoluteUri)));

    public async Task ReloadAsync()
    {
        var apps = await Source.GetCatalogAsync();
        Apps = apps.Select(app => new CatalogApp(app, this)).ToArray();
    }

    public override string ToString() => IsSample ? "Bundled sample (built-in)" : Label;
}
