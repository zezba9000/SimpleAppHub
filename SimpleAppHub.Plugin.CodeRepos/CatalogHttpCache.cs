using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimpleAppHub.Plugin.CodeRepos;

// Private cache for anonymous catalog GETs only. If the transport uses a cookie jar,
// consult it too: handler-added Cookie headers aren't visible in DefaultRequestHeaders.
internal sealed class CatalogHttpCache(string directory, TimeProvider clock, CookieContainer? cookies = null)
{
    private sealed record Entry(byte[] Body, string? ETag, DateTimeOffset? Modified,
        string? CacheControl, DateTimeOffset? Expires, DateTimeOffset Received, DateTimeOffset Date,
        double InitialAgeSeconds, string[] Vary, string Variant);

    internal async Task<(T Value, string? Warning)> ReadAsync<T>(HttpClient client, Uri uri,
        bool revalidate, Func<byte[], T> parse, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var defaults = client.DefaultRequestHeaders;
        bool HasCookies() => cookies?.GetCookieHeader(uri) is { Length: > 0 };
        var path = uri.UserInfo.Length == 0 && Anonymous(defaults) && !HasCookies() && defaults.CacheControl?.NoStore != true
            ? Path.Combine(directory, Hash(Encoding.UTF8.GetBytes(uri.AbsoluteUri)) + ".json") : null;
        var entry = path == null ? null : await ReadEntryAsync(path, token).ConfigureAwait(false);
        T cached = default!;
        CacheControlHeaderValue? policy = null;
        if (entry != null)
        {
            try
            {
                if (entry.Body == null || !Supported(entry.Vary) || entry.Variant != Variant(entry.Vary, defaults) ||
                    (entry.CacheControl != null && !CacheControlHeaderValue.TryParse(entry.CacheControl, out policy)) ||
                    policy?.NoStore == true || (entry.ETag != null && !EntityTagHeaderValue.TryParse(entry.ETag, out _)))
                    entry = null;
                else
                    cached = parse(entry.Body);
            }
            // A damaged record or a change to the catalog parser is just a cache miss.
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { entry = null; }
        }

        token.ThrowIfCancellationRequested();
        if (entry != null && !revalidate && defaults.CacheControl?.NoCache != true && policy?.NoCache != true &&
            IsFresh(entry, policy, clock.GetUtcNow()))
            return (cached, null);

        if (revalidate)
        {
            // Preserve any other directives configured by the caller.
            request.Headers.CacheControl = defaults.CacheControl is { } cc
                ? CacheControlHeaderValue.Parse(cc.ToString()) : new CacheControlHeaderValue();
            request.Headers.CacheControl.NoCache = true;
        }
        if (entry?.ETag is { } tag)
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(tag));
        if (entry?.Modified is { } modified)
            request.Headers.IfModifiedSince = modified;

        bool CanFallBack() => entry != null && policy?.NoCache != true &&
            (policy?.MustRevalidate != true || IsFresh(entry, policy, clock.GetUtcNow())) &&
            request.RequestUri == uri && Anonymous(request.Headers) && !HasCookies() && !token.IsCancellationRequested;
        var sent = clock.GetUtcNow();
        HttpResponseMessage response;
        using var networkTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        networkTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            // Inspect status/policy first: a broken error-page body must not hide a
            // 401/404, and a broken no-store response must still evict its predecessor.
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, networkTimeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (CanFallBack() && Transient(ex))
        {
            return (cached, $"Using cached catalog; refresh failed: {ex.Message}");
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested &&
            (networkTimeout.IsCancellationRequested || ex.InnerException is TimeoutException))
        {
            if (CanFallBack()) return (cached, "Using cached catalog; the refresh timed out.");
            throw new TimeoutException("The catalog request timed out.", ex);
        }

        using (response)
        {
            token.ThrowIfCancellationRequested();
            var received = clock.GetUtcNow();
            var actual = response.RequestMessage ?? request;
            if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.NotModified)
            {
                // Cache directives on a 503 describe the error page, not the last successful catalog.
                if (TransientStatus(response.StatusCode) && actual.RequestUri == uri && Anonymous(actual.Headers) && CanFallBack())
                    return (cached, $"Using cached catalog; refresh returned HTTP {(int)response.StatusCode}.");
                if (path != null && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        or HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    TryDelete(path);
                response.EnsureSuccessStatusCode();
                throw new HttpRequestException($"Expected a complete catalog (HTTP 200), got {(int)response.StatusCode}.");
            }
            var vary = response.Headers.Contains("Vary") ? response.Headers.Vary.ToArray()
                : response.StatusCode == HttpStatusCode.NotModified && entry != null ? entry.Vary : [];
            var control = response.Headers.CacheControl;
            var storable = path != null && Anonymous(actual.Headers) && !HasCookies() && actual.RequestUri == uri &&
                !response.Headers.Contains("Set-Cookie") && control?.NoStore != true &&
                (!response.Headers.Contains("Cache-Control") || control != null) && Supported(vary);
            if (!storable && path != null)
                TryDelete(path);

            var previous = response.StatusCode == HttpStatusCode.NotModified ? entry : null;
            if (response.StatusCode == HttpStatusCode.NotModified &&
                ((previous?.ETag == null && previous?.Modified == null) || actual.RequestUri != uri || !Anonymous(actual.Headers)))
                throw new HttpRequestException("Received HTTP 304 without a matching anonymous catalog request and validator.");
            byte[] body;
            try
            {
                body = previous?.Body ?? await response.Content.ReadAsByteArrayAsync(networkTimeout.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (storable && CanFallBack() && Transient(ex))
            {
                return (cached, $"Using cached catalog; download failed: {ex.Message}");
            }
            catch (OperationCanceledException) when (storable && networkTimeout.IsCancellationRequested && CanFallBack())
            {
                return (cached, "Using cached catalog; the download timed out.");
            }
            var value = previous != null ? cached : parse(body);
            token.ThrowIfCancellationRequested();
            if (storable)
            {
                var date = response.Headers.Date ?? received;
                var age = Math.Max((received - date).TotalSeconds, (response.Headers.Age?.TotalSeconds ?? 0) +
                    Math.Max(0, (received - sent).TotalSeconds));
                var headers = response.Content.Headers;
                var updated = new Entry(body, response.Headers.ETag?.ToString() ?? previous?.ETag,
                    headers.LastModified ?? previous?.Modified, control?.ToString() ?? previous?.CacheControl,
                    headers.Contains("Expires") ? headers.Expires ?? DateTimeOffset.MinValue : previous?.Expires,
                    received, date, age, vary, Variant(vary, actual.Headers));
                await WriteEntryAsync(path!, updated, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return (value, null);
        }
    }

    private static bool IsFresh(Entry entry, CacheControlHeaderValue? policy, DateTimeOffset now)
    {
        var lifetime = policy?.MaxAge?.TotalSeconds ?? (entry.Expires - entry.Date)?.TotalSeconds ?? 300;
        return entry.InitialAgeSeconds + Math.Max(0, (now - entry.Received).TotalSeconds) < lifetime;
    }

    private static bool Anonymous(HttpRequestHeaders headers) => !headers.Contains("Authorization") &&
        !headers.Contains("Proxy-Authorization") && !headers.Contains("Cookie");

    // Unknown Vary fields may be supplied by the transport; don't guess their values.
    // Store only a fingerprint of selected request values, not the headers themselves.
    private static bool Supported(string[]? vary) => vary != null && vary.All(name =>
        name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Accept", StringComparison.OrdinalIgnoreCase) || name.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase));

    private static string Variant(string[] vary, HttpRequestHeaders headers) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(vary.Select(name =>
            headers.NonValidated.TryGetValues(name, out var values) ? values.ToArray() : null)));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool TransientStatus(HttpStatusCode code) => code is HttpStatusCode.RequestTimeout
        or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static bool Transient(HttpRequestException ex) => ex.StatusCode is { } status ? TransientStatus(status)
        : ex.HttpRequestError is HttpRequestError.Unknown or HttpRequestError.ConnectionError
            or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded;

    private static bool CacheIOFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException;

    private static async Task<Entry?> ReadEntryAsync(string path, CancellationToken token)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync<Entry>(stream, cancellationToken: token).ConfigureAwait(false);
        }
        catch (Exception ex) when (CacheIOFailure(ex) || ex is JsonException) { return null; }
    }

    private async Task WriteEntryAsync(string path, Entry entry, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            token.ThrowIfCancellationRequested();
            const UnixFileMode userRW = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(directory);
            else
            {
                Directory.CreateDirectory(directory, userRW | UnixFileMode.UserExecute);
                options.UnixCreateMode = userRW;
            }
            await using (var stream = new FileStream(temp, options))
                await JsonSerializer.SerializeAsync(stream, entry, cancellationToken: token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (CacheIOFailure(ex)) { /* The online result is still valid. */ }
        finally { TryDelete(temp); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (CacheIOFailure(ex)) { /* Best effort in a read-only or unavailable cache. */ }
    }
}
