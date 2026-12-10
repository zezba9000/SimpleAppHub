using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Plugin.Blender;

public sealed partial class BlenderSource
{
    private static readonly Uri DailyIndex = new("https://builder.blender.org/download/daily/?format=json&v=1");
    private static readonly Uri ArchiveIndex = new("https://builder.blender.org/download/daily/archive/?format=json&v=1");
    private const string DailyRoot = "https://cdn.builder.blender.org/download/daily/";
    private sealed record DailyBuild(Version Version, string Id, long Modified, AppPackage Package);

    private async Task<IReadOnlyList<AppVersion>> LoadCurrentBetasAsync(CancellationToken token)
    {
        while (true)
        {
            var cache = Volatile.Read(ref _betas);
            var versions = await cache.LoadAsync(ReadBetasAsync, token).ConfigureAwait(false);
            // A refresh may have raced a slow fetch. Do not revive the superseded offer.
            if (cache == Volatile.Read(ref _betas)) return versions;
        }
    }

    private async Task<IReadOnlyList<AppVersion>> ReadBetasAsync(CancellationToken token)
    {
        // A daily moves into the archive when newer builds arrive. Either index can
        // still supply useful packages when the other one is temporarily offline.
        async Task<(DailyBuild[] Builds, Exception? Error)> ReadIndexAsync(Uri index, string root)
        {
            try
            {
                await using var stream = await _client.GetStreamAsync(index, token).ConfigureAwait(false);
                using var feed = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                if (feed.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Expected an array in the official Blender daily build feed.");
                return (feed.RootElement.EnumerateArray().Select(item => ReadBeta(item, root)).OfType<DailyBuild>().ToArray(), null);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException)
            {
                return ([], ex);
            }
        }
        var feeds = await Task.WhenAll(ReadIndexAsync(DailyIndex, DailyRoot), ReadIndexAsync(ArchiveIndex, DailyRoot + "archive/")).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (feeds.All(f => f.Builds.Length == 0) && feeds.Select(f => f.Error).OfType<Exception>().FirstOrDefault() is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return feeds.SelectMany(f => f.Builds).DistinctBy(b => b.Package.FileName)
            .GroupBy(b => (b.Version, b.Id))
            .OrderByDescending(g => g.Key.Version)
            .ThenByDescending(g => g.Max(b => b.Modified))
            .ThenBy(g => g.Key.Id, StringComparer.Ordinal)
            .Select(g => new AppVersion(g.Key.Id, ReleaseChannel.Beta, OrderPackages(g.Select(b => b.Package))))
            .ToArray();
    }

    private DailyBuild? ReadBeta(JsonElement item, string root)
    {
        string? Text(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        long Number(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out long n) ? n : 0;
        if (item.ValueKind != JsonValueKind.Object || Text("app") != "Blender" || Text("risk_id") != "beta" ||
            Text("release_cycle") != "beta" || Text("patch") != "" || Text("platform") != _os ||
            Number("bitness") != 64 || Number("file_size") <= 0)
            return null;

        var versionText = Text("version");
        var branch = Text("branch");
        var hash = Text("hash");
        long modified = Number("file_mtime");
        if (!Version.TryParse(versionText, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString() != versionText || (branch != "main" && branch != $"v{version.Major}{version.Minor}") ||
            hash is null || !CommitHash().IsMatch(hash) || modified <= 0)
            return null;

        var architecture = Text("architecture");
        Architecture? arch = (_os, architecture) switch
        {
            ("windows", "amd64") or ("linux", "x86_64") => Architecture.X64,
            ("windows", "arm64") or ("linux", "arm64" or "aarch64") => Architecture.Arm64,
            _ => null
        };
        // v1 reports the final extension ("xz", not "tar.xz"). Cross-check the full
        // name and URL rather than inferring a downloadable archive from that field.
        if (arch is null || Text("file_extension") != (_os == "windows" ? "zip" : "xz")) return null;
        var id = $"{versionText}-beta+{branch}.{hash}";
        var stem = $"blender-{id}-{_os}.{architecture}-release";
        var name = stem + (_os == "windows" ? ".zip" : ".tar.xz");
        if (Text("file_name") != name || Text("url") != root + name) return null;
        return new(version, id, modified, PortablePackage(name, new Uri(root + name), stem, arch.Value));
    }

    private async Task<Stream> OpenBetaAsync(AppPackage package, CancellationToken token)
    {
        var cache = Volatile.Read(ref _betas);
        var versions = await cache.LoadAsync(ReadBetasAsync, token).ConfigureAwait(false);
        var official = versions.SelectMany(v => v.Packages).FirstOrDefault(p => p == package);
        if (official is null || cache != Volatile.Read(ref _betas))
            throw new InvalidDataException("This Blender Beta package is not in the current official daily feed.");
        try { return await _client.GetStreamAsync(official.DownloadUri, token).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // The build rotated between discovery and download. Recheck on next selection;
            // never substitute a different build under the originally selected identity.
            Interlocked.CompareExchange(ref _betas, new(), cache);
            throw;
        }
    }

    [GeneratedRegex(@"\A[0-9a-f]{7,40}\z")]
    private static partial Regex CommitHash();
}
