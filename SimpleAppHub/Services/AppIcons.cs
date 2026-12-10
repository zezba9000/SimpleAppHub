using System.Net;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Services;

// Window-scoped: icon traffic never uses catalog cookies, and never holds up a catalog load.
internal sealed class AppIcons(HttpMessageHandler? handler, CancellationToken lifetime) : IDisposable
{
    private readonly HttpClient _client = CreateClient(handler);
    private readonly SemaphoreSlim _downloads = new(4);
    private readonly Dictionary<(Uri? Website, Uri? Icon), (Task<byte[]?> Image, DateTimeOffset Requested)> _sites = [];

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        var client = new HttpClient(handler ?? new HttpClientHandler
        {
            UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
        });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SimpleAppHub/" + HubRelease.Current);
        return client;
    }

    // Called by visible rows on the UI thread. A detached row stops waiting, but another row
    // showing the same site can still share its request. Close cancels all remaining downloads.
    internal Task<byte[]?> GetAsync(object? row, CancellationToken token) => row switch
    {
        CatalogApp entry when entry.Website != null || WebsiteIcons.IsWeb(entry.App.IconUrl) =>
            Site((entry.Website, entry.App.IconUrl)).WaitAsync(token),
        InstalledApp { LaunchFile.Length: > 0 } app => Task.Run(() => InstalledIcons.Read(app, token), token),
        _ => Task.FromResult<byte[]?>(null)
    };

    private Task<byte[]?> Site((Uri? Website, Uri? Icon) site)
    {
        var now = DateTimeOffset.UtcNow;
        if (_sites.TryGetValue(site, out var saved) && (!saved.Image.IsCompleted ||
            now - saved.Requested < (saved.Image.IsCompletedSuccessfully && saved.Image.Result != null
                ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(1)))) return saved.Image;

        if (_sites.Count >= 128 && !_sites.ContainsKey(site))
            _sites.Remove(_sites.MinBy(pair => pair.Value.Requested).Key);
        var task = Task.Run(() => DownloadAsync(site), lifetime);
        _sites[site] = (task, now);
        return task;
    }

    private async Task<byte[]?> DownloadAsync((Uri? Website, Uri? Icon) site)
    {
        await _downloads.WaitAsync(lifetime).ConfigureAwait(false);
        try { return await WebsiteIcons.FetchAsync(_client, site.Website, lifetime, site.Icon).ConfigureAwait(false); }
        finally { _downloads.Release(); }
    }

    public void Dispose()
    {
        _sites.Clear();
        _client.Dispose();
    }
}
