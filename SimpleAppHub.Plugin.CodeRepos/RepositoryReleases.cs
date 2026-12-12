using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Plugin.CodeRepos;

internal sealed record RepositoryAsset(string Name, Uri Url);
internal sealed record RepositoryRelease(string Tag, ReleaseChannel Channel, IReadOnlyList<RepositoryAsset> Assets);
internal sealed record ReleaseList(IReadOnlyList<RepositoryRelease> Releases, DateTimeOffset FreshUntil);

internal static partial class RepositoryReleases
{
    private const int ReleaseLimit = 20;
    private static readonly string PageSize = $"per_page={ReleaseLimit}";
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };

    internal static Uri Endpoint(Uri repository, out string project)
    {
        if (!repository.IsAbsoluteUri || repository.Scheme is not ("http" or "https") || !repository.IsDefaultPort ||
            repository.UserInfo.Length != 0 || repository.Host is not ("github.com" or "gitlab.com"))
            throw new InvalidDataException("Release discovery requires a public github.com or gitlab.com repository URL.");

        var github = repository.Host == "github.com";
        var parts = repository.AbsolutePath[1..].TrimEnd('/').Split('/');
        if (github && parts is [_, _, "releases"])
            parts = parts[..2];
        else if (!github && parts is [.., "-", "releases"])
            parts = parts[..^2];
        if (parts.Length < 2 || (github && parts.Length != 2))
            throw new InvalidDataException("Expected a repository home or releases URL.");
        if (parts[^1].EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            parts[^1] = parts[^1][..^4];
        if (!parts.All(ProjectComponent))
            throw new InvalidDataException("Invalid repository path for release discovery.");
        project = string.Join('/', parts);
        return new Uri(github ? $"https://api.github.com/repos/{project}/releases?{PageSize}"
            : $"https://gitlab.com/api/v4/projects/{Uri.EscapeDataString(project)}/releases?{PageSize}");
    }

    private static bool ProjectComponent(string s) => s is not ("" or "." or ".." or "-") &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    internal static async Task<ReleaseList> ReadAsync(HttpClient client, Uri endpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "https" || !endpoint.IsDefaultPort || endpoint.UserInfo.Length != 0 ||
            endpoint.Fragment.Length != 0 || (endpoint.Query.Length != 0 && endpoint.Query != "?" + PageSize) || !IsReleaseCollection(endpoint))
            throw new InvalidDataException("Invalid release API endpoint.");
        // The catalog's client may be shared across origins. A credential intended for
        // a private catalog must not become a default credential for the public release API.
        var defaults = client.DefaultRequestHeaders;
        if (defaults.Contains("Authorization") || defaults.Contains("Proxy-Authorization") || defaults.Contains("Cookie") ||
            defaults.Contains("Private-Token") || defaults.Contains("Job-Token"))
            throw new InvalidOperationException("Public release discovery requires a client without default credentials.");

        var github = endpoint.Host == "api.github.com";
        var releases = new List<(DateTimeOffset? Date, RepositoryRelease Release)>();
        var now = DateTimeOffset.UtcNow;
        var freshUntil = now.AddMinutes(5);
        var page = 1;
        Uri? url = endpoint;
        while (url != null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("SimpleAppHub/1.0");
            request.Headers.Accept.ParseAdd(github ? "application/vnd.github+json" : "application/json");
            request.Headers.CacheControl = new() { NoCache = true };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (github && (response.RequestMessage?.RequestUri is not { } target || SameCollection(endpoint, target)) &&
                await IsRateLimitedAsync(response, token).ConfigureAwait(false))
            {
                // Discard any partial API result; read one consistent window from GitHub's public releases page.
                var releasesPage = new Uri("https://github.com/" + endpoint.AbsolutePath["/repos/".Length..]);
                return await ReadGitHubWebAsync(client, releasesPage, token).ConfigureAwait(false);
            }
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException($"Expected a complete releases page; received HTTP {(int)response.StatusCode}.");
            if (response.RequestMessage?.RequestUri is { } actual && !SameCollection(endpoint, actual))
                throw new InvalidDataException("Release API redirected outside its release collection.");
            var policy = response.Headers.CacheControl;
            var responseDate = response.Headers.Date ?? now;
            var lifetime = policy?.MaxAge ?? (response.Content.Headers.Expires - responseDate) ?? TimeSpan.FromMinutes(5);
            var age = Math.Max((now - responseDate).TotalSeconds, response.Headers.Age?.TotalSeconds ?? 0);
            var pageExpiry = policy is { NoCache: true } or { NoStore: true } ? now :
                now.AddSeconds(Math.Clamp(lifetime.TotalSeconds - age, 0, 300));
            if (pageExpiry < freshUntil) freshUntil = pageExpiry;
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, JsonOptions, token).ConfigureAwait(false);
            foreach (var item in Array(json.RootElement, "release list"))
            {
                token.ThrowIfCancellationRequested();
                if (Flag(item, github ? "draft" : "upcoming_release")) continue;
                var date = Timestamp(item, github ? "published_at" : "released_at");
                if (!github && date > now) continue;
                date ??= Timestamp(item, "created_at");
                var tag = Text(item, "tag_name");
                if (string.IsNullOrWhiteSpace(tag)) throw new InvalidDataException("Release has no tag_name.");
                var assets = item.GetProperty("assets");
                var files = new List<RepositoryAsset>();
                foreach (var asset in Array(github ? assets : assets.GetProperty("links"), github ? "assets" : "assets.links"))
                {
                    token.ThrowIfCancellationRequested();
                    var file = github ? GitHubAsset(asset) : GitLabAsset(asset);
                    if (file != null) files.Add(file);
                }
                releases.Add((date, new(tag, Channel(tag, github && Flag(item, "prerelease")), files.AsReadOnly())));
                if (releases.Count == ReleaseLimit) break;
            }
            url = releases.Count == ReleaseLimit ? null : NextPage(response, endpoint, url, github, page);
            ++page;
        }

        // Stable sort preserves the host's order for tied or absent timestamps.
        var ordered = releases.OrderByDescending(r => r.Date).Select(r => r.Release)
            .DistinctBy(r => r.Tag, StringComparer.Ordinal).ToArray();
        token.ThrowIfCancellationRequested();
        return new(ordered, freshUntil);
    }

    private static async Task<bool> IsRateLimitedAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return true;
        if (response.StatusCode != HttpStatusCode.Forbidden) return false;
        if (response.Headers.RetryAfter != null || response.ReasonPhrase?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true ||
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")) return true;
        // GitHub can report a secondary rate limit only in its JSON error message.
        return (await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)).Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReleaseCollection(Uri uri)
    {
        var path = uri.AbsolutePath.Split('/');
        return uri.Host switch
        {
            "api.github.com" => path is ["", "repos", var owner, var repo, "releases"] && ProjectComponent(owner) && ProjectComponent(repo),
            "gitlab.com" => path is ["", "api", "v4", "projects", var id, "releases"] &&
                Uri.UnescapeDataString(id).Split('/') is { Length: >= 2 } parts && parts.All(ProjectComponent),
            _ => false
        };
    }

    private static bool SameCollection(Uri endpoint, Uri link)
    {
        if (link.Scheme != "https" || link.Host != endpoint.Host || !link.IsDefaultPort || link.UserInfo.Length != 0 ||
            link.Fragment.Length != 0) return false;
        if (link.AbsolutePath.Equals(endpoint.AbsolutePath, StringComparison.OrdinalIgnoreCase)) return true;
        var path = link.AbsolutePath.Split('/');
        return (endpoint.Host == "api.github.com" ? path is ["", "repositories", _, "releases"] :
            path is ["", "api", "v4", "projects", _, "releases"]) && path[^2].Length > 0 && path[^2].All(char.IsAsciiDigit);
    }

    private static Uri? NextPage(HttpResponseMessage response, Uri endpoint, Uri url, bool github, int page)
    {
        Uri? next = null;
        void CheckNumber(string? text)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || (long)value != (long)page + 1)
                throw new InvalidDataException("Release API returned an invalid next page.");
        }
        if (!github && response.Headers.TryGetValues("X-Next-Page", out var pages))
            foreach (var value in pages)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                CheckNumber(value.Trim());
                var parameters = System.Web.HttpUtility.ParseQueryString(url.Query);
                parameters["page"] = value.Trim();
                next = new UriBuilder(endpoint) { Query = parameters.ToString() }.Uri;
            }
        if (response.Headers.TryGetValues("Link", out var links))
        {
            foreach (var header in links)
            foreach (Match match in PageLinks().Matches(header))
            {
                if (!match.Groups["rel"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("next", StringComparer.OrdinalIgnoreCase))
                    continue;
                if (!Uri.TryCreate(url, match.Groups["url"].Value, out var link) || !SameCollection(endpoint, link))
                    throw new InvalidDataException("Release API returned an untrusted pagination URL.");
                var parameters = System.Web.HttpUtility.ParseQueryString(link.Query);
                CheckNumber(parameters["page"]);
                if (parameters["per_page"] is { } size &&
                    (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1 or > 100))
                    throw new InvalidDataException("Release API returned an invalid page size.");
                // Numeric project-ID links are normal on both hosts. Rebuild on the original
                // collection and never forward credentials or unrelated parameters from a link.
                foreach (var key in parameters.AllKeys)
                    if (key?.ToLowerInvariant() is not ("page" or "per_page")) parameters.Remove(key);
                next = new UriBuilder(endpoint) { Query = parameters.ToString() }.Uri;
            }
        }
        return next;
    }

    [GeneratedRegex("""<(?<url>[^<>]*)>\s*(?:;\s*[^=;,]+\s*=\s*(?:"[^"]*"|[^;,"]+)\s*)*?;\s*rel\s*=\s*(?:"(?<rel>[^"]*)"|(?<rel>[^;,\s]+))""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PageLinks();

    private static JsonElement.ArrayEnumerator Array(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw new InvalidDataException($"Expected {name} to be an array.");

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) ? value.GetString() : null;

    private static bool Flag(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.GetBoolean();

    private static DateTimeOffset? Timestamp(JsonElement item, string key) =>
        Text(item, key) is not { } text ? null :
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date :
        throw new InvalidDataException($"Release has an invalid {key} timestamp.");

    private static ReleaseChannel Channel(string tag, bool prerelease)
    {
        var label = ChannelLabel().Match(tag).Groups[1].Value.ToLowerInvariant();
        return label switch
        {
            "alpha" => ReleaseChannel.Alpha,
            "testing" or "test" or "nightly" or "dev" or "snapshot" => ReleaseChannel.Testing,
            "beta" or "rc" or "preview" => ReleaseChannel.Beta,
            _ => prerelease ? ReleaseChannel.Beta : ReleaseChannel.Release
        };
    }

    [GeneratedRegex(@"(?:^|[^a-z])(alpha|beta|testing|test|nightly|dev|snapshot|rc|preview)(?:$|[^a-z])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChannelLabel();

    private static Uri? AssetUrl(string? text) =>
        !string.IsNullOrWhiteSpace(text) && !text.Contains('\\') && !text.Any(char.IsControl) &&
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri : null;

    private static bool FileName(string? name) => !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        !name.Any(c => c is '/' or '\\' || char.IsControl(c));

    private static RepositoryAsset? GitHubAsset(JsonElement item)
    {
        if (Text(item, "state") is { } state && state != "uploaded") return null;
        var name = Text(item, "name");
        return FileName(name) && AssetUrl(Text(item, "browser_download_url")) is { } url ? new(name!, url) : null;
    }

    private static RepositoryAsset? GitLabAsset(JsonElement item)
    {
        var direct = AssetUrl(Text(item, "direct_asset_url"));
        var external = AssetUrl(Text(item, "url"));
        if ((direct ?? external) is not { } url) return null;
        // A GitLab link name can be a display label. A direct download URL may also
        // end in an opaque alias, while its external link contains the actual filename.
        static string? Leaf(Uri? uri) => uri == null ? null : Uri.UnescapeDataString(uri.Segments[^1]);
        var candidates = new[] { Text(item, "name"), Leaf(direct), Leaf(external) }.Where(FileName).OfType<string>().ToArray();
        var name = candidates.FirstOrDefault(n => PackageTarget.FromAssetName(n) != null)
            ?? candidates.FirstOrDefault(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(Path.HasExtension) ?? candidates.FirstOrDefault();
        return name == null ? null : new(name, url);
    }
}
