using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using SimpleAppHub.Plugin;

namespace SimpleAppHub.Plugin.CodeRepos;

public partial class CodeReposSource(HttpClient client, Uri catalogUri) : IAppSourcePlugin
{
    private delegate Task<IReadOnlyList<AppVersion>> VersionSource(CancellationToken token);
    private sealed record Snapshot(IReadOnlyList<AppInfo> Apps, Dictionary<string, VersionSource> Versions);

    private readonly HttpClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly Uri _catalogUri = ValidateCatalogUri(catalogUri);
    private readonly PackageHost _host = PackageHost.Current;
    private readonly CatalogHttpCache? _cache;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private volatile Snapshot? _snapshot;
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };

    internal CodeReposSource(HttpClient client, Uri catalogUri, PackageHost host) : this(client, catalogUri) => _host = host;

    /// <summary>Enables the per-user catalog cache for a public feed. Pass the transport's cookie jar if cookies are enabled.</summary>
    public CodeReposSource(HttpClient client, Uri catalogUri, string cacheDirectory, TimeProvider? clock = null,
        CookieContainer? cookies = null) : this(client, catalogUri)
    {
        if (!_catalogUri.IsFile) _cache = new CatalogHttpCache(cacheDirectory, clock ?? TimeProvider.System, cookies);
    }

    public string Id => "coderepos";
    public string Name => "Code Repos";
    public AppMenuPolicy MenuPolicy => AppMenuPolicy.ManifestOrCatalog;
    public string? LastCacheWarning { get; private set; }

    public async Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken cancellationToken = default)
        => (await LoadAsync(useSnapshot: false, revalidate: false, cancellationToken).ConfigureAwait(false)).Apps;

    public async Task<IReadOnlyList<AppInfo>> RefreshCatalogAsync(CancellationToken cancellationToken = default)
        => (await LoadAsync(useSnapshot: false, revalidate: true, cancellationToken).ConfigureAwait(false)).Apps;

    public async Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        var snapshot = await LoadAsync(useSnapshot: true, revalidate: false, cancellationToken).ConfigureAwait(false);
        if (!snapshot.Versions.TryGetValue(app.Id, out var source))
            throw new KeyNotFoundException($"App '{app.Id}' is not in this catalog.");
        return await source(cancellationToken).ConfigureAwait(false);
    }

    public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        cancellationToken.ThrowIfCancellationRequested();
        var uri = package.DownloadUri;
        if (uri is not { IsAbsoluteUri: true })
            throw new InvalidDataException("A package download URI must be absolute.");
        if (IsHttp(uri))
            return _client.GetStreamAsync(uri, cancellationToken);

        var path = GetLocalPackagePath(uri, "Package");
        // The catalog's folder is trusted, but links inside it may point outside it.
        var root = CatalogDirectory;
        for (var item = path; item != root; item = Path.GetDirectoryName(item)!)
        {
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Local package path passes through a link: '{item}'.");
        }
        return Task.FromResult<Stream>(File.OpenRead(path));
    }

    private async Task<Snapshot> LoadAsync(bool useSnapshot, bool revalidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (useSnapshot && _snapshot is { } cached)
            return cached;

        await _refresh.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (useSnapshot && _snapshot is { } loaded)
                return loaded;
            Snapshot snapshot;
            string? warning = null;
            if (_cache != null)
            {
                (snapshot, warning) = await _cache.ReadAsync(_client, _catalogUri, revalidate, bytes =>
                {
                    using var json = JsonDocument.Parse(bytes, JsonOptions);
                    return ParseCatalog(json.RootElement, token);
                }, token).ConfigureAwait(false);
            }
            else
            {
                await using var stream = _catalogUri.IsFile ? (Stream)File.OpenRead(_catalogUri.LocalPath)
                    : await _client.GetStreamAsync(_catalogUri, token).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream, JsonOptions, token).ConfigureAwait(false);
                snapshot = ParseCatalog(json.RootElement, token);
            }
            token.ThrowIfCancellationRequested();
            LastCacheWarning = warning;
            _snapshot = snapshot;
            return snapshot;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid catalog JSON at '{_catalogUri}': {ex.Message}", ex);
        }
        finally
        {
            _refresh.Release();
        }
    }

    private Snapshot ParseCatalog(JsonElement root, CancellationToken token)
    {
        var apps = new List<AppInfo>();
        var versions = new Dictionary<string, VersionSource>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var item in ArrayProperty(root, "apps", "$"))
        {
            token.ThrowIfCancellationRequested();
            var path = $"$.apps[{index++}]";
            var repository = StringProperty(item, "repository", path);
            if (!Uri.TryCreate(repository, UriKind.Absolute, out var repositoryUri) || !IsHttp(repositoryUri))
                throw Invalid(path + ".repository", "expected an absolute HTTP(S) repository URL");

            VersionSource source;
            string? project = null;
            if (item.TryGetProperty("versions", out _))
            {
                if (item.TryGetProperty("packageTargets", out _) || item.TryGetProperty("packageTargetFallbacks", out _))
                    throw Invalid(path, "use app-level packageTargets for repository discovery or per-version targets with explicit versions");
                var listed = ParseVersions(item, path, token);
                source = _ => Task.FromResult(listed);
            }
            else
            {
                var endpoint = RepositoryReleases.Endpoint(repositoryUri, out project);
                source = new RepositoryPointer(this, endpoint, ParseAssetRules(item, path)).LoadAsync;
            }
            string Field(string key, string? fallback, bool allowEmpty = false) =>
                fallback != null && !item.TryGetProperty(key, out _) ? fallback : StringProperty(item, key, path, allowEmpty);
            var id = Field("id", project == null ? null : $"{repositoryUri.Host}/{project}");
            var app = new AppInfo(id, Field("name", project?.Split('/')[^1]), Field("publisher", project?.Split('/')[0]),
                Field("category", project == null ? null : "Other"), Field("description", project == null ? null : "", allowEmpty: true), repositoryUri)
                { Website = OptionalWebUrl(item, "website", path), IconUrl = OptionalWebUrl(item, "iconUrl", path) };
            if (!versions.TryAdd(id, source))
                throw Invalid(path + ".id", $"duplicate app ID '{id}'");
            apps.Add(app);
        }
        return new Snapshot(apps.AsReadOnly(), versions);
    }

    private static Uri? OptionalWebUrl(JsonElement app, string field, string path)
    {
        if (!app.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String || !Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri) ||
            !IsHttp(uri) || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || !uri.IsWellFormedOriginalString())
            throw Invalid(path + "." + field, "expected an absolute HTTP(S) URL with a host and no credentials");
        return uri;
    }

    private IReadOnlyList<AppVersion> ParseVersions(JsonElement app, string appPath, CancellationToken token)
    {
        var versions = new List<AppVersion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ArrayProperty(app, "versions", appPath))
        {
            token.ThrowIfCancellationRequested();
            var path = $"{appPath}.versions[{versions.Count}]";
            var version = StringProperty(item, "version", path);
            if (!seen.Add(version))
                throw Invalid(path + ".version", $"duplicate version '{version}'");
            var text = StringProperty(item, "channel", path);
            if (!Enum.TryParse<ReleaseChannel>(text, ignoreCase: true, out var channel) ||
                !text.Equals(Enum.GetName(channel), StringComparison.OrdinalIgnoreCase))
                throw Invalid(path + ".channel", "expected Release, Beta, Alpha, or Testing");
            versions.Add(new AppVersion(version, channel, ParsePackages(item, path, token)));
        }
        return versions.AsReadOnly();
    }

    private IReadOnlyList<AppPackage> ParsePackages(JsonElement version, string versionPath, CancellationToken token)
    {
        var packages = new List<AppPackage>();
        var offers = new HashSet<(string OS, Architecture Arch, Uri Uri)>();
        var hasTargets = version.TryGetProperty("packageTargets", out var targets);
        if (!hasTargets || version.TryGetProperty("packages", out _))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var item in ArrayProperty(version, "packages", versionPath))
            {
                token.ThrowIfCancellationRequested();
                var path = $"{versionPath}.packages[{index++}]";
                var (uri, fileName) = ResolvePackage(item, path, _catalogUri);
                var target = PackageTarget.FromAssetName(fileName);
                if (target == null) continue;
                if (!names.Add(fileName))
                    throw Invalid(path, $"duplicate package filename '{fileName}'");
                offers.Add((target.OS, target.Architecture, uri));
                if (target.OS == _host.OS)
                    packages.Add(new AppPackage(fileName, uri, target.WarningOn(_host))
                        { UpdateKey = target.UpdateKey(PortableArchiveFormat.Zip) });
            }
        }
        if (hasTargets)
            AddPackageTargets(targets, versionPath + ".packageTargets", packages, offers, token);
        return packages.AsReadOnly();
    }

    private (Uri Uri, string FileName) ResolvePackage(JsonElement value, string path, Uri baseUri)
    {
        var reference = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(reference) || reference.Contains('\\') || reference.Any(char.IsControl) ||
            !Uri.TryCreate(baseUri, reference, out var uri))
            throw Invalid(path, "expected a package URI or a relative URL path");
        if (!IsHttp(uri))
            GetLocalPackagePath(uri, path);
        return (uri, Uri.UnescapeDataString(uri.Segments[^1]));
    }

    private string CatalogDirectory => Path.GetDirectoryName(Path.GetFullPath(_catalogUri.LocalPath))!;

    private string GetLocalPackagePath(Uri uri, string context)
    {
        if (!_catalogUri.IsFile || !IsLocalFile(uri))
            throw Invalid(context, "expected HTTP(S); only local catalogs can reference local files");
        var root = CatalogDirectory;
        string path;
        try
        {
            path = Path.GetFullPath(uri.LocalPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException($"{context}: invalid local package path.", ex);
        }
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative is "." or ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            (OperatingSystem.IsWindows() && relative.Contains(':')))
            throw Invalid(context, "local package must be inside the catalog directory");
        return Path.Combine(root, relative);
    }

    private static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;
    private static bool IsLocalFile(Uri uri) => uri.IsFile && !uri.IsUnc && (uri.Host.Length == 0 || uri.IsLoopback);

    private static Uri ValidateCatalogUri(Uri catalogUri)
    {
        ArgumentNullException.ThrowIfNull(catalogUri);
        if (!catalogUri.IsAbsoluteUri || !(IsHttp(catalogUri) ||
            (IsLocalFile(catalogUri) && Path.IsPathFullyQualified(catalogUri.LocalPath) && Path.GetFileName(catalogUri.LocalPath).Length > 0)))
            throw new ArgumentException("Expected an absolute HTTP(S) catalog URL or a local file URI.", nameof(catalogUri));
        return catalogUri;
    }

    private static JsonElement Property(JsonElement item, string key, string path)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw Invalid(path, "expected an object");
        if (!item.TryGetProperty(key, out var value))
            throw Invalid(path + "." + key, "required property is missing");
        return value;
    }

    private static JsonElement.ArrayEnumerator ArrayProperty(JsonElement item, string key, string path)
    {
        var value = Property(item, key, path);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw Invalid(path + "." + key, "expected an array");
    }

    private static string StringProperty(JsonElement item, string key, string path, bool allowEmpty = false)
    {
        var value = Property(item, key, path);
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid(path + "." + key, "expected a string");
        var text = value.GetString()!.Trim();
        if (!allowEmpty && text.Length == 0)
            throw Invalid(path + "." + key, "must not be empty");
        return text;
    }

    private static InvalidDataException Invalid(string path, string reason) => new($"{path}: {reason}.");
}
