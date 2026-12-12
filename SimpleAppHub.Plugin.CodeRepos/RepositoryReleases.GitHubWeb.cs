using System.Globalization;
using System.Net;
using HtmlAgilityPack;

namespace SimpleAppHub.Plugin.CodeRepos;

internal static partial class RepositoryReleases
{
    private sealed record WebRelease(string Tag, bool Prerelease, DateTimeOffset Published, Uri? Fragment,
        IReadOnlyList<RepositoryAsset> InlineAssets);

    // Public, signed-out release pages are independent of GitHub's REST quota. They expose
    // both release badges and the actual uploaded assets (often in a deferred HTML fragment).
    private static async Task<ReleaseList> ReadGitHubWebAsync(HttpClient client, Uri page, CancellationToken token)
    {
        var cards = new List<WebRelease>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Uri? current = page;
        int noStore = 0;
        for (int number = 1; current != null && number <= ReleaseLimit; number++)
        {
            var doc = await GetPage(current, token).ConfigureAwait(false);
            var sections = doc.SelectNodes("//section[@data-release-anchor or starts-with(@id,'release-')]");
            if (sections == null)
            {
                if (number == 1 && doc.Descendants("h2").Any(h =>
                    Text(h).Replace('’', '\'').Contains("There aren't any releases", StringComparison.OrdinalIgnoreCase))) break;
                throw new InvalidDataException("GitHub rate-limited its API and its public release list could not be read.");
            }
            foreach (var section in sections)
            {
                var anchors = section.Descendants("a");
                var tagLink = anchors.Select(a => GitHubLink(page, a, "href")).FirstOrDefault(uri =>
                    uri?.AbsolutePath.StartsWith(page.AbsolutePath + "/tag/", StringComparison.OrdinalIgnoreCase) == true)
                    ?? throw new InvalidDataException("GitHub release is missing its tag link.");
                var tag = Uri.UnescapeDataString(tagLink.AbsolutePath[(page.AbsolutePath.Length + "/tag/".Length)..]);
                if (!seen.Add(tag)) continue;
                var utc = section.Descendants("relative-time").FirstOrDefault()?.GetAttributeValue("datetime", "");
                if (!DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                    throw new InvalidDataException($"GitHub release '{tag}' is missing its publication date.");
                bool prerelease = section.Descendants("span").Any(s => s.HasClass("Label") && Text(s) == "Pre-release" && OutsideNotes(s));
                var assets = section.Descendants("details").FirstOrDefault(d =>
                    OutsideNotes(d) && d.Element("summary")?.DescendantsAndSelf().Any(s => Text(s) == "Assets") == true)
                    ?? throw new InvalidDataException($"GitHub release '{tag}' is missing its asset list.");
                var node = assets.Descendants("include-fragment").FirstOrDefault();
                Uri? fragment = null;
                if (node != null)
                {
                    fragment = GitHubLink(page, node, "data-deferred-src") ?? GitHubLink(page, node, "src");
                    var prefix = page.AbsolutePath + "/expanded_assets/";
                    if (fragment == null || fragment.Query.Length != 0 ||
                        !fragment.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        Uri.UnescapeDataString(fragment.AbsolutePath[prefix.Length..]) != tag)
                        throw new InvalidDataException($"Unexpected asset list for GitHub release '{tag}'.");
                }
                cards.Add(new(tag, prerelease, date, fragment, fragment == null ? AssetLinks(assets, page, tag) : []));
                if (cards.Count == ReleaseLimit) break;
            }
            var next = doc.SelectSingleNode("//a[@rel='next']");
            if (cards.Count == ReleaseLimit || next == null) break;
            current = new Uri($"{page}?page={number + 1}");
            if (GitHubLink(page, next, "href") != current)
                throw new InvalidDataException("Unexpected GitHub release pagination link.");
        }

        var results = new RepositoryRelease[cards.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, cards.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token }, async (i, ct) =>
        {
            var card = cards[i];
            var assets = card.InlineAssets;
            if (card.Fragment != null)
            {
                var doc = await GetPage(card.Fragment, ct).ConfigureAwait(false);
                var list = doc.SelectSingleNode("//ul") ?? throw new InvalidDataException($"Missing GitHub assets for '{card.Tag}'.");
                assets = AssetLinks(list, page, card.Tag);
            }
            results[i] = new(card.Tag, Channel(card.Tag, card.Prerelease), assets);
        }).ConfigureAwait(false);
        var ordered = Enumerable.Range(0, cards.Count).OrderByDescending(i => cards[i].Published).Select(i => results[i]).ToArray();
        return new(ordered, DateTimeOffset.UtcNow.AddMinutes(noStore == 0 ? 5 : 0));

        async Task<HtmlNode> GetPage(Uri url, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("SimpleAppHub/1.0");
            request.Headers.Accept.ParseAdd("text/html");
            request.Headers.AcceptLanguage.ParseAdd("en");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri is { } actual && actual != url)
                throw new InvalidDataException("GitHub did not return the requested public release page.");
            if (response.Headers.CacheControl?.NoStore == true) Interlocked.Exchange(ref noStore, 1);
            await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, ct).ConfigureAwait(false);
            var html = new HtmlDocument();
            html.LoadHtml(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return html.DocumentNode;
        }
    }

    private static string Text(HtmlNode node) => HtmlEntity.DeEntitize(node.InnerText).Trim();
    private static bool OutsideNotes(HtmlNode node) => !node.Ancestors().Any(n => n.HasClass("markdown-body"));

    private static Uri? GitHubLink(Uri page, HtmlNode node, string attribute) =>
        node.GetAttributeValue(attribute, null) is { Length: > 0 } link &&
        Uri.TryCreate(page, HtmlEntity.DeEntitize(link), out var uri) && uri.Scheme == "https" &&
        uri.Host == page.Host && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    private static IReadOnlyList<RepositoryAsset> AssetLinks(HtmlNode node, Uri page, string tag)
    {
        var prefix = $"{page.AbsolutePath}/download/";
        return node.Descendants("a").Select(a => GitHubLink(page, a, "href")).OfType<Uri>()
            .Where(u => u.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && u.Query.Length == 0)
            .Where(u => u.AbsolutePath[prefix.Length..].Split('/') is [var version, _] && Uri.UnescapeDataString(version) == tag)
            .Select(u => new RepositoryAsset(Uri.UnescapeDataString(u.Segments[^1]), u))
            .Where(a => FileName(a.Name)).Distinct().ToArray();
    }
}
