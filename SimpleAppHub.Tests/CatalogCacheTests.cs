using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;

namespace SimpleAppHub.Tests;

internal static class CatalogCacheTests
{
    private static readonly Uri Feed = new("https://store.invalid/catalogs/feed.json");
    private const string FirstTag = "\"one\"", SecondTag = "\"two\"";
    private static readonly string PackageName =
        (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "macos" : "linux") + "X-x64.zip";

    public static async Task RunAsync()
    {
        Func<Fixture, Task>[] scenarios = [FreshnessAndRefresh, LastModified, DefaultLifetime, StorageDirectives,
            OfflineFallback, InvalidReplacement, CorruptDiskEntry, SeparateFeeds, PrivateVariants, LocalFilesAndPackages, Cancellation];
        foreach (var scenario in scenarios)
        {
            using var f = new Fixture();
            try
            {
                await scenario(f);
                f.VerifyRequests();
            }
            catch (Exception ex) { throw new InvalidOperationException($"Catalog cache: {scenario.Method.Name}", ex); }
        }
    }

    private static async Task FreshnessAndRefresh(Fixture f)
    {
        f.Reply(Catalog("1", "max-age=60", FirstTag));
        await f.Read("1");
        f.Clock.Advance(59);
        var reopened = f.Source();
        await f.Read("1", reopened); // Fresh on disk; no transport response is available.

        f.Clock.Advance(2);
        f.Reply(NotModified("max-age=120"), ifTag: FirstTag);
        await f.Read("1", reopened);
        f.Clock.Advance(119);
        reopened = f.Source();
        await f.Read("1", reopened); // 304 renewed both the lifetime and the validation time.

        f.Reply(Catalog("2", "max-age=60", SecondTag), ifTag: FirstTag);
        await f.Read("2", reopened, refresh: true); // Manual refresh bypasses freshness.
        await f.Read("2");
        f.Clock.Advance(61);
        f.Reply(new HttpResponseMessage(HttpStatusCode.NotModified), ifTag: SecondTag);
        await f.Read("2");
        f.Clock.Advance(59);
        await f.Read("2"); // A headerless 304 retains the previous Cache-Control.
        f.Clock.Advance(2);
        f.Reply(Catalog("3"), ifTag: SecondTag);
        await f.Read("3");
    }

    private static async Task LastModified(Fixture f)
    {
        var modified = f.Clock.GetUtcNow().AddDays(-1);
        var response = Catalog("1");
        response.Headers.Date = f.Clock.GetUtcNow();
        response.Content.Headers.Expires = response.Headers.Date.Value.AddSeconds(15);
        response.Content.Headers.LastModified = modified;
        f.Reply(response);
        await f.Read("1");
        f.Clock.Advance(14);
        await f.Read("1");
        f.Clock.Advance(2);
        f.Reply(NotModified("max-age=60"), ifModified: modified);
        await f.Read("1");
    }

    private static async Task DefaultLifetime(Fixture f)
    {
        f.Reply(Catalog("1")); // Neither freshness headers nor validators.
        await f.Read("1");
        f.Clock.Advance(299);
        await f.Read("1");
        f.Clock.Advance(1);
        f.Reply(Catalog("2"));
        await f.Read("2");
    }

    private static async Task StorageDirectives(Fixture f)
    {
        f.Reply(Catalog("1", "no-cache, max-age=3600", FirstTag));
        await f.Read("1");
        var reopened = f.Source();
        f.Reply(NotModified("no-cache, max-age=3600"), ifTag: FirstTag);
        await f.Read("1", reopened); // May store, but must validate before reuse.

        f.Reply(Catalog("2", "no-store, max-age=3600", SecondTag), ifTag: FirstTag);
        await f.Read("2", reopened);
        f.Reply(Catalog("3", "no-store, max-age=3600", SecondTag));
        await f.Read("3", reopened); // No in-memory fresh hit or validator.
        f.Reply(Catalog("4", "max-age=60"));
        await f.Read("4"); // The previous storable entry is gone too.
    }

    private static async Task OfflineFallback(Fixture f)
    {
        f.Reply(Catalog("1", "max-age=10", FirstTag));
        await f.Read("1");
        f.Clock.Advance(11);
        var reopened = f.Source();
        f.Expect(_ => throw new HttpRequestException("Fixture offline."), ifTag: FirstTag);
        await f.Read("1", reopened, stale: true);

        f.Reply(Catalog("2", "max-age=10, must-revalidate", SecondTag), ifTag: FirstTag);
        await f.Read("2", reopened, refresh: true); // Successful refresh clears the stale warning.
        f.Clock.Advance(11);
        f.Expect(_ => throw new HttpRequestException("Fixture offline."), ifTag: SecondTag);
        await Throws<HttpRequestException>(() => f.Source().GetCatalogAsync(default));
    }

    private static async Task InvalidReplacement(Fixture f)
    {
        f.Reply(Catalog("1", "max-age=1, must-revalidate", FirstTag));
        await f.Read("1");
        f.Clock.Advance(2);
        foreach (var invalid in new[] { "{", """{"apps":[{}]}""" })
        {
            f.Reply(JsonResponse(invalid, "max-age=3600", SecondTag), ifTag: FirstTag);
            await Throws<InvalidDataException>(() => f.Source().GetCatalogAsync(default));
        }
        // A 304 supplies no replacement body: recovery requires the old body AND validator.
        f.Reply(NotModified("max-age=60"), ifTag: FirstTag);
        await f.Read("1");
        await f.Read("1");
    }

    private static async Task CorruptDiskEntry(Fixture f)
    {
        f.Reply(Catalog("1", "max-age=3600", FirstTag));
        await f.Read("1");
        var files = Directory.GetFiles(f.CacheDirectory, "*", SearchOption.AllDirectories);
        Check(files.Length > 0, "Nothing was persisted in the configured cache.");
        foreach (var file in files) File.WriteAllText(file, "truncated");
        f.Reply(Catalog("2", "max-age=3600", SecondTag)); // No usable representation to revalidate.
        await f.Read("2");
        await f.Read("2");
    }

    private static async Task SeparateFeeds(Fixture f)
    {
        (Uri Uri, string Version)[] feeds = [(Feed, "1"), (new(Feed, "?channel=test"), "2"),
            (new(Feed, "?channel=beta"), "3"), (new(Feed, "../other/feed.json"), "4")];
        foreach (var (uri, version) in feeds)
        {
            f.Reply(Catalog(version, "max-age=60"), uri: uri);
            await f.Read(version, uri: uri);
        }
        foreach (var (uri, version) in feeds)
            await f.Read(version, uri: uri);
    }

    private static async Task LocalFilesAndPackages(Fixture f)
    {
        var path = Path.Combine(f.DirectoryPath, "catalog.json");
        var uri = new Uri(path);
        var local = f.Source(uri);
        File.WriteAllText(path, Json("1"));
        await f.Read("1", local, uri: uri);
        File.WriteAllText(path, Json("2"));
        await f.Read("2", local, uri: uri);
        Check(!Directory.Exists(f.CacheDirectory) || !Directory.EnumerateFiles(f.CacheDirectory, "*",
            SearchOption.AllDirectories).Any(), "Local catalog wrote an HTTP cache entry.");

        f.Reply(Catalog("1", "max-age=3600"));
        var source = f.Source();
        var package = await f.Read("1", source);
        foreach (var label in new[] { "original", "replacement" })
        {
            var bytes = HubFixture.PortableZip(label);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Headers.CacheControl = CacheControlHeaderValue.Parse("max-age=3600");
            f.Reply(response, uri: package.DownloadUri);
            using var stream = await source.OpenPackageAsync(package);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            Check(bytes.SequenceEqual(buffer.ToArray()), "Package download reused the wrong bytes.");
        }
    }

    private static async Task PrivateVariants(Fixture f)
    {
        var cookies = new CookieContainer();
        var source = f.Source(cookies: cookies);
        f.Reply(Catalog("public", "max-age=3600", FirstTag));
        await f.Read("public", source);
        cookies.Add(Feed, new Cookie("session", "example"));
        f.Reply(Catalog("personal", "max-age=3600"));
        await f.Read("personal", source); // Cookie-bearing requests must not use the anonymous entry.
        await f.Read("public"); // Nor overwrite it with personalized results.

        var varied = Catalog("varied", "max-age=3600", SecondTag);
        varied.Headers.Vary.Add("*");
        f.Reply(varied, ifTag: FirstTag);
        await f.Read("varied", refresh: true);
        f.Reply(Catalog("new"));
        await f.Read("new"); // Vary: * can't be matched on a later request.
    }

    private static async Task Cancellation(Fixture f)
    {
        f.Reply(Catalog("1", "max-age=60", FirstTag));
        await f.Read("1");
        await Throws<OperationCanceledException>(() => f.Source().GetCatalogAsync(new CancellationToken(true)));

        f.Clock.Advance(61);
        using var cts = new CancellationTokenSource();
        f.Expect(token =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The HTTP request did not receive caller cancellation.");
        }, ifTag: FirstTag);
        await Throws<OperationCanceledException>(() => f.Source().GetCatalogAsync(cts.Token));
        f.Reply(NotModified("max-age=60"), ifTag: FirstTag);
        await f.Read("1"); // Cancellation neither returned stale success nor destroyed the entry.
    }

    private static string Json(string version) => JsonSerializer.Serialize(new
    {
        apps = new[] { new {
            id = "demo", name = $"Demo {version}", publisher = "Example", category = "Tools",
            description = "Catalog cache fixture", repository = "https://example.invalid/repo",
            versions = new[] { new { version, channel = "Release", packages = new[] { $"assets/{version}/{PackageName}" } } }
        } }
    });

    private static HttpResponseMessage Catalog(string version, string? policy = null, string? tag = null)
        => JsonResponse(Json(version), policy, tag);

    private static HttpResponseMessage JsonResponse(string json, string? policy, string? tag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (policy != null) response.Headers.CacheControl = CacheControlHeaderValue.Parse(policy);
        if (tag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        return response;
    }

    private static HttpResponseMessage NotModified(string policy) => new(HttpStatusCode.NotModified)
    {
        Headers = { CacheControl = CacheControlHeaderValue.Parse(policy) }
    };

    private static async Task<AppPackage> Read(this Fixture f, string version, CodeReposSource? source = null, bool refresh = false,
        bool stale = false, Uri? uri = null)
    {
        source ??= f.Source(uri);
        var apps = refresh ? await source.RefreshCatalogAsync(default) : await source.GetCatalogAsync(default);
        f.VerifyRequests();
        var app = apps.Single();
        Check(app.Id == "demo" && app.Name == $"Demo {version}", $"Expected Demo {version}; got {app}.");
        Check(stale ? !string.IsNullOrWhiteSpace(source.LastCacheWarning) : source.LastCacheWarning is null,
            $"Expected stale={stale}; warning: '{source.LastCacheWarning}'.");
        var release = (await source.GetVersionsAsync(app)).Single();
        Check(release.Version == version && release.Channel == ReleaseChannel.Release, "Wrong release in snapshot.");
        var package = release.Packages.Single();
        var expected = new Uri(uri ?? Feed, $"assets/{version}/{PackageName}");
        Check(package.DownloadUri == expected, $"Expected package at {expected}, got {package.DownloadUri}.");
        return package;
    }

    private static async Task Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2030, 3, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    // At most one expected GET at a time. Record violations even if the source catches a transport error.
    private sealed class Fixture : HttpMessageHandler
    {
        public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("SimpleAppHub-cache-").FullName;
        public string CacheDirectory => Path.Combine(DirectoryPath, "cache");
        public ManualClock Clock { get; } = new();
        private readonly HttpClient client;
        private Func<HttpRequestMessage, CancellationToken, HttpResponseMessage>? next;
        private string? violation;

        public Fixture() => client = new HttpClient(this, disposeHandler: false);
        public CodeReposSource Source(Uri? uri = null, CookieContainer? cookies = null) => new(client, uri ?? Feed, CacheDirectory, Clock, cookies);

        public void Reply(HttpResponseMessage response, string? ifTag = null, DateTimeOffset? ifModified = null, Uri? uri = null)
            => Expect(_ => response, ifTag, ifModified, uri);

        public void Expect(Func<CancellationToken, HttpResponseMessage> respond, string? ifTag = null,
            DateTimeOffset? ifModified = null, Uri? uri = null)
        {
            VerifyRequests();
            next = (request, token) =>
            {
                var tags = request.Headers.IfNoneMatch.Select(t => t.ToString()).ToArray();
                if (request.Method != HttpMethod.Get || request.RequestUri != (uri ?? Feed) ||
                    !tags.SequenceEqual(ifTag is null ? [] : new[] { ifTag }) || request.Headers.IfModifiedSince != ifModified)
                    throw new InvalidOperationException(violation =
                        $"Expected GET {uri ?? Feed}, ETag '{ifTag}', modified '{ifModified}'; got {request}.");
                var response = respond(token);
                response.RequestMessage = request;
                return response;
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var send = next ?? throw new InvalidOperationException(violation = $"Unexpected request: {request}");
            next = null;
            return Task.FromResult(send(request, token));
        }

        public void VerifyRequests()
        {
            if (violation != null) throw new InvalidOperationException(violation);
            Check(next == null, "The expected HTTP request was never made.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                client.Dispose();
                Directory.Delete(DirectoryPath, recursive: true);
            }
            base.Dispose(disposing);
        }
    }
}
