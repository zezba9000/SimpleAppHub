using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Plugin.Blender;

public sealed partial class BlenderSource : IAppSourcePlugin, IPluginSettings
{
    private static readonly Uri ReleaseRoot = new("https://download.blender.org/release/");
    private static readonly AppInfo Blender = new("blender", "Blender", "Blender Foundation", "Graphics",
        "Free and open-source 3D creation suite for modeling, animation, rendering and more.",
        new Uri("https://projects.blender.org/blender/blender"));
    private static readonly IReadOnlyList<AppInfo> Catalog = [Blender];
    // The upstream index goes back to Blender 1.0. Only request recent series, once Blender is selected.
    private const int RecentSeries = 6;

    private readonly HttpClient _client;
    private readonly string? _os;
    private readonly Architecture _architecture;
    private readonly SemaphoreSlim _discovery = new(1, 1);
    private IReadOnlyList<AppVersion>? _versions;

    public BlenderSource(HttpClient client) : this(client,
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : null,
        RuntimeInformation.OSArchitecture) { }

    internal BlenderSource(HttpClient client, string? os, Architecture architecture)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _os = os;
        _architecture = architecture;
    }

    public string Id => "blender";
    public string Name => "Blender";
    public IReadOnlyList<PluginSetting> Settings => [];
    public void ApplySettings(IReadOnlyDictionary<string, string> values) { }

    public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Catalog);
    }

    public async Task<IReadOnlyList<AppInfo>> RefreshCatalogAsync(CancellationToken cancellationToken = default)
    {
        await LoadVersionsAsync(refresh: true, cancellationToken).ConfigureAwait(false);
        return Catalog;
    }

    public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!string.Equals(app.Id, Blender.Id, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"App '{app.Id}' is not in the Blender catalog.");
        return LoadVersionsAsync(refresh: false, cancellationToken);
    }

    private async Task<IReadOnlyList<AppVersion>> LoadVersionsAsync(bool refresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_os is null) return []; // The official macOS packages are DMGs, not portable archives.
        await _discovery.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!refresh && _versions is not null) return _versions;
            var index = await _client.GetStringAsync(ReleaseRoot, token).ConfigureAwait(false);
            var series = Links(index)
                .Select(link => SeriesName().Match(link))
                .Select(m => m.Success && Version.TryParse(m.Groups["series"].Value, out var v) ? v : null)
                .OfType<Version>().Where(v => v.Major >= 3).Distinct().OrderDescending().Take(RecentSeries).ToArray();
            if (series.Length == 0) throw new InvalidDataException("No modern Blender release directories found in the official index.");

            var listings = await Task.WhenAll(series.Select(v => ReadSeriesAsync(v, token))).ConfigureAwait(false);
            var versions = listings.SelectMany(list => list)
                .GroupBy(item => item.Version)
                .OrderByDescending(group => group.Key)
                .Select(group => new AppVersion(group.Key.ToString(), ReleaseChannel.Release,
                    group.Select(item => item.Package).OrderBy(p => p.PlatformWarning is not null)
                        .ThenBy(p => p.FileName, StringComparer.Ordinal).ToArray()))
                .ToArray();
            token.ThrowIfCancellationRequested();
            return _versions = versions; // A cancelled or failed discovery never replaces the last good snapshot.
        }
        finally
        {
            _discovery.Release();
        }
    }

    private async Task<List<(Version Version, AppPackage Package)>> ReadSeriesAsync(Version series, CancellationToken token)
    {
        var uri = new Uri(ReleaseRoot, $"Blender{series}/");
        var html = await _client.GetStringAsync(uri, token).ConfigureAwait(false);
        var packages = new List<(Version, AppPackage)>();
        foreach (var name in Links(html).Distinct(StringComparer.Ordinal))
        {
            if (!TryParsePackage(name, out var version, out var package) ||
                version.Major != series.Major || version.Minor != series.Minor) continue;
            packages.Add((version, package));
        }
        return packages;
    }

    public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParsePackage(package.FileName, out _, out var official) || package.DownloadUri != official.DownloadUri)
            throw new InvalidDataException("Expected an official portable Blender release URL for this platform.");
        return _client.GetStreamAsync(official.DownloadUri, cancellationToken);
    }

    private bool TryParsePackage(string name, out Version version, out AppPackage package)
    {
        version = null!;
        package = null!;
        var match = ArchiveName().Match(name);
        if (!match.Success || match.Groups["os"].Value != _os ||
            match.Groups["ext"].Value != (_os == "windows" ? "zip" : "tar.xz") ||
            !Version.TryParse(match.Groups["version"].Value, out var parsed)) return false;

        version = parsed;
        var arch = match.Groups["arch"].Value == "x64" ? Architecture.X64 : Architecture.Arm64;
        var warning = arch == _architecture ? null : $"Package targets {arch}; this system is {_architecture}.";
        package = new(name, new Uri(ReleaseRoot, $"Blender{version.Major}.{version.Minor}/{name}"), warning)
        {
            ArchiveFormat = _os == "windows" ? PortableArchiveFormat.Zip : PortableArchiveFormat.TarXz,
            PortableLaunchPath = match.Groups["stem"].Value + (_os == "windows" ? "/blender.exe" : "/blender")
        };
        return true;
    }

    // nginx autoindex lists direct children as simple relative hrefs. Use href rather than the
    // displayed filename (which autoindex may truncate); only exact series/archive names are accepted.
    private static IEnumerable<string> Links(string html) =>
        Anchor().Matches(html).Select(m => m.Groups["href"].Value);

    [GeneratedRegex("""<a\s+href\s*=\s*["'](?<href>[^"'<>]+)["']""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"\ABlender(?<series>[0-9]+\.[0-9]+)/\z")]
    private static partial Regex SeriesName();

    [GeneratedRegex(@"\A(?<stem>blender-(?<version>[0-9]+\.[0-9]+\.[0-9]+)-(?<os>windows|linux)-(?<arch>x64|arm64))\.(?<ext>zip|tar\.xz)\z")]
    private static partial Regex ArchiveName();
}
