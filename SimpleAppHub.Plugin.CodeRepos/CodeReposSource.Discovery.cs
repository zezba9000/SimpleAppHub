using System.Text.Json;

namespace SimpleAppHub.Plugin.CodeRepos;

public partial class CodeReposSource
{
    private sealed record AssetRule(PackageTarget Target, string Asset, string? Launch, PortableArchiveFormat Format);

    private static IReadOnlyList<AssetRule> ParseAssetRules(JsonElement app, string path)
    {
        if (!app.TryGetProperty("packageTargets", out var targets)) return [];
        var rules = new List<AssetRule>();
        foreach (var (target, entry, entryPath) in TargetEntries(targets, path + ".packageTargets"))
        {
            ValidateTargetFields(entry, "asset", entryPath);
            var asset = StringProperty(entry, "asset", entryPath);
            var example = asset.Replace("{tag}", "v1").Replace("{version}", "1");
            if (!PortableComponent(example) || example.Contains('{') || example.Contains('}'))
                throw Invalid(entryPath + ".asset", "expected a filename with optional {tag} or {version} placeholders");
            var format = MappedFormat(example, target.OS, entryPath + ".asset");
            var launch = entry.TryGetProperty("launch", out var value) ? ValidateLaunchPath(value, entryPath + ".launch") : null;
            rules.Add(new(target, asset, launch, format));
        }
        return rules;
    }

    // Scoped to the catalog snapshot. Reload and Update replace the pointer even if the
    // catalog body is unchanged; changing channels can reuse a recent complete release list.
    private sealed class RepositoryPointer(CodeReposSource source, Uri endpoint, IReadOnlyList<AssetRule> rules)
    {
        private readonly SemaphoreSlim _read = new(1, 1);
        private IReadOnlyList<AppVersion>? _versions;
        private DateTimeOffset _freshUntil;

        internal async Task<IReadOnlyList<AppVersion>> LoadAsync(CancellationToken token)
        {
            await _read.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_versions != null && DateTimeOffset.UtcNow < _freshUntil) return _versions;
                var list = await RepositoryReleases.ReadAsync(source._client, endpoint, token).ConfigureAwait(false);
                var result = new List<AppVersion>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var release in list.Releases)
                {
                    token.ThrowIfCancellationRequested();
                    var tag = release.Tag;
                    var version = tag.Length > 1 && tag[0] is 'v' or 'V' && char.IsAsciiDigit(tag[1]) ? tag[1..] : tag;
                    if (!PortableComponent(version) || seen.Contains(version)) continue;
                    var packages = source.MatchAssets(release, version, rules);
                    if (packages.Count == 0) continue;
                    seen.Add(version);
                    result.Add(new AppVersion(version, release.Channel, packages));
                }
                token.ThrowIfCancellationRequested();
                var versions = result.AsReadOnly();
                _freshUntil = list.FreshUntil;
                _versions = _freshUntil > DateTimeOffset.UtcNow ? versions : null;
                return versions;
            }
            finally { _read.Release(); }
        }
    }

    private IReadOnlyList<AppPackage> MatchAssets(RepositoryRelease release, string version, IReadOnlyList<AssetRule> rules)
    {
        var byName = release.Assets.Distinct().ToLookup(a => a.Name, StringComparer.Ordinal);
        var mapped = new HashSet<string>(StringComparer.Ordinal);
        var packages = new List<AppPackage>();
        foreach (var rule in rules)
        {
            var name = rule.Asset.Replace("{tag}", release.Tag).Replace("{version}", version);
            mapped.Add(name); // An explicit target takes precedence over filename inference on every OS.
            if (rule.Target.OS != _host.OS || !byName.Contains(name)) continue;
            packages.Add(MappedPackage(rule.Target, name, Download(name), rule.Format, rule.Launch));
        }
        foreach (var assets in byName)
        {
            if (mapped.Contains(assets.Key) || PackageTarget.FromAssetName(assets.Key) is not { } target || target.OS != _host.OS) continue;
            packages.Add(new AppPackage(assets.Key, Download(assets.Key), target.WarningOn(_host))
                { UpdateKey = target.UpdateKey(PortableArchiveFormat.Zip) });
        }
        return packages.AsReadOnly();

        Uri Download(string name) => byName[name].Count() == 1 ? byName[name].First().Url :
            throw Invalid(release.Tag, $"ambiguous published asset '{name}'");
    }
}
