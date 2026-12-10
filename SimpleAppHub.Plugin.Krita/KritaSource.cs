using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Plugin.Krita;

public sealed partial class KritaSource : IAppSourcePlugin, IPluginSettings
{
    private const string Stable = "https://download.kde.org/stable/krita/";
    private const string Attic = "https://download.kde.org/Attic/krita/";
    private const string Unstable = "https://download.kde.org/unstable/krita/";
    private static readonly AppInfo Krita = new("krita", "Krita", "Krita Foundation", "Graphics",
        "Free and open-source digital painting and illustration software.", new Uri("https://invent.kde.org/graphics/krita"))
        { Website = new Uri("https://krita.org/") };
    private static readonly IReadOnlyList<AppInfo> Catalog = [Krita];

    private readonly HttpClient _client;
    private readonly string? _os;
    private readonly Architecture _architecture;
    private readonly IndexCache _stable = new(), _attic = new();
    private IndexCache _betas = new();

    public KritaSource(HttpClient client) : this(client,
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : null,
        RuntimeInformation.OSArchitecture) { }

    internal KritaSource(HttpClient client, string? os, Architecture architecture)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _os = os;
        _architecture = architecture;
    }

    public string Id => "krita";
    public string Name => "Krita";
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
        if (_os is "windows" or "linux")
        {
            Interlocked.Exchange(ref _betas, new());
            await Task.WhenAll(ReadAsync(Stable, cancellationToken, refresh: true),
                ReadAsync(Attic, cancellationToken, refresh: true)).ConfigureAwait(false);
        }
        return Catalog;
    }

    public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken cancellationToken = default) =>
        DiscoverAsync(app, [Stable, Attic, Unstable], cancellationToken);

    public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, ReleaseChannel channel,
        CancellationToken cancellationToken = default) =>
        DiscoverAsync(app, channel switch
        {
            ReleaseChannel.Release => [Stable, Attic],
            ReleaseChannel.Beta => [Unstable],
            _ => []
        }, cancellationToken);

    private sealed record Build(string Name, Version Number, int? Beta);
    private sealed record Offer(Build Build, AppPackage Package);

    private async Task<IReadOnlyList<AppVersion>> DiscoverAsync(AppInfo app, string[] roots, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!string.Equals(app.Id, Krita.Id, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"App '{app.Id}' is not in the Krita catalog.");
        token.ThrowIfCancellationRequested();
        if (_os is not ("windows" or "linux")) return [];
        var requests = roots.Select(root => ReadAsync(root, token)).ToArray();
        try { await Task.WhenAll(requests).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is (HttpRequestException or IOException or InvalidDataException or OperationCanceledException) &&
            requests.Any(r => r.IsCompletedSuccessfully && r.Result.Length != 0))
        {
            // Current, historical and beta indexes fail independently. Keep the working offers;
            // the failed index has not been cached and can be retried on the next selection.
        }
        token.ThrowIfCancellationRequested();
        return requests.Where(r => r.IsCompletedSuccessfully).SelectMany(r => r.Result)
            .GroupBy(o => o.Build).OrderByDescending(g => g.Key.Number)
            .ThenBy(g => g.Key.Beta.HasValue).ThenByDescending(g => g.Key.Beta)
            .Select(g => new AppVersion(g.Key.Name, g.Key.Beta is null ? ReleaseChannel.Release : ReleaseChannel.Beta,
                g.Select(o => o.Package).DistinctBy(p => p.FileName) // Prefer stable over an identical Attic copy.
                    .OrderBy(p => p.PlatformWarning is not null).ThenBy(p => p.FileName, StringComparer.Ordinal).ToArray()))
            .ToArray();
    }

    private async Task<Offer[]> ReadAsync(string root, CancellationToken token, bool refresh = false)
    {
        while (true)
        {
            var cache = root == Stable ? _stable : root == Attic ? _attic : Volatile.Read(ref _betas);
            var offers = await cache.LoadAsync(() => ReadIndexAsync(root, token), token, refresh).ConfigureAwait(false);
            // A new Beta selection need not wait for a fetch superseded by a refresh;
            // the old selection must not revive its stale result either.
            if (root != Unstable || cache == Volatile.Read(ref _betas)) return offers;
        }
    }

    private sealed class IndexCache
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Offer[]? _offers;
        public async Task<Offer[]> LoadAsync(Func<Task<Offer[]>> read, CancellationToken token, bool refresh)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!refresh && _offers is not null) return _offers;
                var offers = await read().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return _offers = offers;
            }
            finally { _gate.Release(); }
        }
    }

    private async Task<Offer[]> ReadIndexAsync(string root, CancellationToken token)
    {
        var links = await ListAsync(root, token).ConfigureAwait(false);
        var builds = links.Where(n => n.EndsWith('/')).Select(n => ParseBuild(n[..^1], root))
            .OfType<Build>().OrderByDescending(b => b.Number).ThenByDescending(b => b.Beta).ToArray();
        // The Attic has over a hundred version directories, not one listing per series.
        // Sample multiple series so an older maintained branch isn't crowded out by newer patches.
        var selected = root switch
        {
            Stable => builds.Take(6),
            Unstable => builds.Take(9),
            _ => builds.GroupBy(b => (b.Number.Major, b.Number.Minor)).Take(4).SelectMany(g => g.Take(2))
                // Krita's download page identifies 4.4.3 as the last Windows 32-bit release.
                .Concat(builds.Where(b => _os == "windows" && b.Name == "4.4.3")).Distinct()
        };
        using var limit = new SemaphoreSlim(3); // Per index; a slow beta service does not block stable callers.
        var listings = await Task.WhenAll(selected.Select(async build =>
        {
            await limit.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var names = await ListAsync(root + build.Name + "/", token).ConfigureAwait(false);
                return names.Select(name => Package(root, build, name)).OfType<AppPackage>().Select(p => new Offer(build, p));
            }
            finally { limit.Release(); }
        })).ConfigureAwait(false);
        return listings.SelectMany(o => o).ToArray();
    }

    private async Task<string[]> ListAsync(string url, CancellationToken token)
    {
        var html = await _client.GetStringAsync(url, token).ConfigureAwait(false);
        var links = Anchor().Matches(html).Select(m => m.Groups["href"].Value).Distinct(StringComparer.Ordinal).ToArray();
        // Distinguish an empty KDE directory from an HTTP 200 error/login page.
        if (!links.Contains(new Uri(new Uri(url), "../").AbsolutePath) && !links.Contains("../"))
            throw new InvalidDataException($"No KDE directory listing at {url}.");
        return links;
    }

    private static Build? ParseBuild(string name, string root)
    {
        var match = VersionName().Match(name);
        if (!match.Success || !Version.TryParse(match.Groups["number"].Value, out var number) ||
            number.ToString() != match.Groups["number"].Value || (root == Unstable) != match.Groups["beta"].Success)
            return null;
        if (root != Unstable) return new(name, number, null);
        return int.TryParse(match.Groups["beta"].Value, out var beta) ? new(name, number, beta) : null;
    }

    private AppPackage? Package(string root, Build build, string name)
    {
        Architecture? arch;
        string launch;
        PortableArchiveFormat format;
        if (_os == "windows" && name.EndsWith(".zip", StringComparison.Ordinal))
        {
            var stem = name[..^4];
            arch = stem == $"krita-x64-{build.Name}" ? Architecture.X64 :
                stem == $"krita-x86-{build.Name}" ? Architecture.X86 :
                stem == $"krita-arm64-{build.Name}" ? Architecture.Arm64 : null;
            // This published beta omits the architecture and has a non-matching ZIP root.
            // The central directory gives the launcher below; its PE machine is 0x8664 (AMD64).
            if (root == Unstable && build.Name == "5.2.3-beta1" && stem == "krita-5.2.3-beta1")
            {
                arch = Architecture.X64;
                stem += "-3e827a72";
            }
            launch = stem + "/bin/krita.exe";
            format = PortableArchiveFormat.Zip;
        }
        else if (_os == "linux" && name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
        {
            var stem = name[..^".AppImage".Length];
            arch = stem == $"krita-{build.Name}-x86_64" ? Architecture.X64 :
                stem == $"krita-{build.Name}-aarch64" ? Architecture.Arm64 :
                stem == $"krita-{build.Name}-i686" ? Architecture.X86 : null;
            launch = name; // KDE uses both .AppImage and .appimage. Preserve the actual filename.
            format = PortableArchiveFormat.AppImage;
        }
        else return null;

        if (arch is null) return null;
        return new(name, new Uri(root + build.Name + "/" + name),
            arch == _architecture ? null : $"Package targets {arch}; this system is {_architecture}.")
        {
            UpdateKey = $"{_os}-{arch.Value.ToString().ToLowerInvariant()}-{format.ToString().ToLowerInvariant()}",
            ArchiveFormat = format, PortableLaunchPath = launch
        };
    }

    public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        cancellationToken.ThrowIfCancellationRequested();
        var url = package.DownloadUri?.OriginalString;
        foreach (var root in new[] { Stable, Attic, Unstable })
        {
            if (url?.StartsWith(root, StringComparison.Ordinal) != true) continue;
            var parts = url[root.Length..].Split('/');
            if (parts.Length == 2 && parts[1] == package.FileName && ParseBuild(parts[0], root) is { } build &&
                Package(root, build, parts[1]) is { } official && official == package)
                return _client.GetStreamAsync(official.DownloadUri, cancellationToken);
        }
        throw new InvalidDataException("Expected an official portable Krita package for this platform.");
    }

    [GeneratedRegex("""<a\s+href\s*=\s*["'](?<href>[^"'<>]+)["']""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Anchor();
    [GeneratedRegex(@"\A(?<number>[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?)(?:-beta(?<beta>[1-9][0-9]*))?\z")]
    private static partial Regex VersionName();
}
