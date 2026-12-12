using System.Security.Cryptography;
using System.Text;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Services;

internal sealed class CatalogApp(AppInfo app, CatalogFeed feed)
{
    public AppInfo App { get; } = app;
    public CatalogFeed Feed { get; } = feed;
    public Uri? Website => WebsiteIcons.IsWeb(App.Website) ? App.Website : null;
}

internal sealed class CatalogFeed(Uri address, Func<IAppSourcePlugin> createSource)
{
#if !DEBUG
    // Code Repos uses host/owner/repo as the ID when a repository pointer omits "id".
    private static readonly HashSet<string> InternalAppIds = new(StringComparer.OrdinalIgnoreCase)
        { "simpleapphub.welcome", "simpleapphub.testapp", "github.com/zezba9000/SimpleAppHub.TestApp" };
#endif
    public CatalogFeed(IAppSourcePlugin plugin) : this(new Uri("plugin:" + Uri.EscapeDataString(plugin.Id)), () => plugin)
    {
        Key = "plugin:" + plugin.Id.ToLowerInvariant();
        PluginName = plugin.Name;
    }

    private string? PluginName { get; }
    // Validate the source on load so an unsupported saved address can still be edited or removed.
    private readonly Lazy<IAppSourcePlugin> _source = new(createSource);
    private readonly SemaphoreSlim _reload = new(1, 1);
    public Uri Address { get; } = address;
    public IAppSourcePlugin Source => _source.Value;
    public bool IsSample => HubSettings.SameCatalog(Address, HubSettings.SampleCatalog);
    public string AddressText => Address.IsFile ? Address.LocalPath : Address.AbsoluteUri;
    public string Label => PluginName ?? (IsSample ? "Bundled sample" :
        HubSettings.SameCatalog(Address, HubSettings.DefaultCatalog) ? "SimpleAppHub Catalogs (default)" : AddressText);
    public IReadOnlyList<CatalogApp> Apps { get; private set; } = [];
    public bool IsLoading { get; set; }
    public string? LoadError { get; set; }

    // Sample installs survive moving the hub. User catalog keys distinguish overlapping
    // app IDs without writing private catalog URLs into shared installation folders.
    public string Key { get; } = HubSettings.SameCatalog(address, HubSettings.SampleCatalog) ? "sample" :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.IsFile && OperatingSystem.IsWindows()
            ? address.LocalPath.ToUpperInvariant() : address.AbsoluteUri)));

    public async Task ReloadAsync(bool revalidate = false, CancellationToken cancellationToken = default)
    {
        // An update can be requested while startup is still reading this source. Publish the fresh result last.
        await _reload.WaitAsync(cancellationToken);
        try
        {
            IEnumerable<AppInfo> apps = revalidate ? await Source.RefreshCatalogAsync(cancellationToken) : await Source.GetCatalogAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
#if !DEBUG
            // Filter JSON catalogs at consumption time, including cached catalogs and local copies.
            if (PluginName == null)
                apps = apps.Where(app => !InternalAppIds.Contains(app.Id));
#endif
            Apps = apps.Select(app => new CatalogApp(app, this)).ToArray();
            LoadError = Source.LastCacheWarning is { } warning ? $"{Label}: {warning}" : null;
        }
        finally { _reload.Release(); }
    }

    public override string ToString() => IsSample ? "Bundled sample (built-in)" : Label;
}
