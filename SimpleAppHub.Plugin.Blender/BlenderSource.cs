using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Plugin.Blender;

public sealed partial class BlenderSource : IAppSourcePlugin, IPluginSettings
{
    private static readonly Uri ReleaseRoot = new("https://download.blender.org/release/");
    private static readonly AppInfo Blender = new("blender", "Blender", "Blender Foundation", "Graphics",
        "Free and open-source 3D creation suite for modeling, animation, rendering and more.",
        new Uri("https://projects.blender.org/blender/blender"))
    {
        Website = new Uri("https://www.blender.org/"),
        IconUrl = new Uri("https://docs.blender.org/manual/en/latest/_static/favicon.png")
    };
    private static readonly IReadOnlyList<AppInfo> Catalog = [Blender];
    // The upstream index goes back to Blender 1.0. Only request recent series, once Blender is selected.
    private const int RecentSeries = 6;

    private readonly HttpClient _client;
    private readonly string? _os;
    private readonly Architecture _architecture;
    private readonly VersionCache _releases = new();
    private VersionCache _betas = new();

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
    public AppMenuPolicy MenuPolicy => AppMenuPolicy.InstalledLauncher;
    public IReadOnlyList<PluginSetting> Settings => [];
    public void ApplySettings(IReadOnlyDictionary<string, string> values) { }

    public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Catalog);
    }

    public async Task<IReadOnlyList<AppInfo>> RefreshCatalogAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Dailies rotate. Invalidate even an empty snapshot, but do not contact (or wait on)
        // the build service when refreshing the stable release index.
        Interlocked.Exchange(ref _betas, new());
        if (_os is not null)
            await _releases.LoadAsync(ReadReleasesAsync, cancellationToken, refresh: true).ConfigureAwait(false);
        return Catalog;
    }

    public async Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken cancellationToken = default)
    {
        var stable = GetVersionsAsync(app, ReleaseChannel.Release, cancellationToken);
        var beta = GetVersionsAsync(app, ReleaseChannel.Beta, cancellationToken);
        try
        {
            await Task.WhenAll(stable, beta).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
        {
            // Legacy callers can still use offers from the working service. A channel-specific
            // request reports the actual error and can retry independently.
            if (stable.IsCompletedSuccessfully) return stable.Result;
            if (beta.IsCompletedSuccessfully && beta.Result.Count != 0) return beta.Result;
            throw;
        }
        return beta.Result.Count == 0 ? stable.Result : stable.Result.Concat(beta.Result)
            .OrderByDescending(v => Version.Parse(v.Version.Split('-')[0])).ToArray();
    }

    public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, ReleaseChannel channel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!string.Equals(app.Id, Blender.Id, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"App '{app.Id}' is not in the Blender catalog.");
        cancellationToken.ThrowIfCancellationRequested();
        return (_os, channel) switch
        {
            (not null, ReleaseChannel.Release) => _releases.LoadAsync(ReadReleasesAsync, cancellationToken),
            (not null, ReleaseChannel.Beta) => LoadCurrentBetasAsync(cancellationToken),
            _ => Task.FromResult<IReadOnlyList<AppVersion>>([])
        };
    }

    private sealed class VersionCache
    {
        private readonly SemaphoreSlim _discovery = new(1, 1);
        private IReadOnlyList<AppVersion>? _versions;

        public async Task<IReadOnlyList<AppVersion>> LoadAsync(Func<CancellationToken, Task<IReadOnlyList<AppVersion>>> read,
            CancellationToken token, bool refresh = false)
        {
            await _discovery.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!refresh && _versions is not null) return _versions;
                var versions = await read(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return _versions = versions;
            }
            finally { _discovery.Release(); }
        }
    }

    private async Task<IReadOnlyList<AppVersion>> ReadReleasesAsync(CancellationToken token)
    {
        var index = await _client.GetStringAsync(ReleaseRoot, token).ConfigureAwait(false);
        var series = Links(index)
            .Select(link => SeriesName().Match(link))
            .Select(m => m.Success && Version.TryParse(m.Groups["series"].Value, out var v) ? v : null)
            .OfType<Version>().Where(v => v.Major >= 3).Distinct().OrderDescending().Take(RecentSeries).ToArray();
        if (series.Length == 0) throw new InvalidDataException("No modern Blender release directories found in the official index.");

        var listings = await Task.WhenAll(series.Select(v => ReadSeriesAsync(v, token))).ConfigureAwait(false);
        return listings.SelectMany(list => list)
            .GroupBy(item => item.Version)
            .OrderByDescending(group => group.Key)
            .Select(group => new AppVersion(group.Key.ToString(), ReleaseChannel.Release,
                OrderPackages(group.Select(item => item.Package))))
            .ToArray();
    }

    private static AppPackage[] OrderPackages(IEnumerable<AppPackage> packages) =>
        packages.Distinct().OrderBy(p => p.PlatformWarning is not null).ThenBy(p => p.FileName, StringComparer.Ordinal).ToArray();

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
        if (TryParsePackage(package.FileName, out _, out var official) && package.DownloadUri == official.DownloadUri)
            return _client.GetStreamAsync(official.DownloadUri, cancellationToken);
        if (_os is not null && (package.DownloadUri?.OriginalString == DailyRoot + package.FileName ||
            package.DownloadUri?.OriginalString == DailyRoot + "archive/" + package.FileName))
            return OpenBetaAsync(package, cancellationToken);
        throw new InvalidDataException("Expected an official portable Blender URL for this platform.");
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
        package = PortablePackage(name, new Uri(ReleaseRoot, $"Blender{version.Major}.{version.Minor}/{name}"),
            match.Groups["stem"].Value, arch);
        return true;
    }

    private AppPackage PortablePackage(string name, Uri uri, string stem, Architecture arch)
    {
        var warning = arch == _architecture ? null : $"Package targets {arch}; this system is {_architecture}.";
        var format = _os == "windows" ? PortableArchiveFormat.Zip : PortableArchiveFormat.TarXz;
        return new(name, uri, warning)
        {
            UpdateKey = $"{_os}-{arch.ToString().ToLowerInvariant()}-{format.ToString().ToLowerInvariant()}",
            ArchiveFormat = format,
            PortableLaunchPath = stem + (_os == "windows" ? "/blender.exe" : "/blender")
        };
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
