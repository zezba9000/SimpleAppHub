using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Services;

internal static class WebsiteIcons
{
    private const int HtmlLimit = 128 * 1024, IconLimit = 512 * 1024, MaxLinks = 4;

    // Only scan link/base elements. Ignore comments and raw-text elements, including when
    // the bounded prefix ends in the middle of one. No script, stylesheet or SVG rendering.
    private const RegexOptions HtmlOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
        RegexOptions.Singleline | RegexOptions.NonBacktracking;
    private static readonly Regex HeadTags = new(
        """<!--.*?(?:-->|\z)|<script\b[^>]*>.*?(?:</script\s*>|\z)|<style\b[^>]*>.*?(?:</style\s*>|\z)|<(?<tag>link|base)\s+(?<attrs>(?:[^<>"']|"[^"]*"|'[^']*')*)>""",
        HtmlOptions);
    private static readonly Regex Attributes = new(
        """(?<name>[^\s=/"'<>]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'<>]+)))?""",
        HtmlOptions);

    // The supplied client must be anonymous and have automatic redirects disabled, so each
    // destination is checked before the request. The deadline covers headers AND body reads.
    internal static async Task<byte[]?> FetchAsync(HttpClient client, Uri? website, CancellationToken token, Uri? iconUrl = null)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            if (IsWeb(iconUrl) && await ReadAsync(client, iconUrl, IconLimit, prefix: false, deadline.Token).ConfigureAwait(false) is { } direct &&
                IconRaster.ToSmallPng(direct.Bytes) is { } artwork) return artwork;
            if (!IsWeb(website)) return null;
            var page = await ReadAsync(client, website, HtmlLimit, prefix: true, deadline.Token).ConfigureAwait(false);
            var document = page?.Address ?? website;
            var icons = page is null ? [] : IconLinks(Encoding.UTF8.GetString(page.Value.Bytes), document);
            foreach (var address in icons.Append(new Uri(document, "/favicon.ico")).Distinct())
            {
                var icon = await ReadAsync(client, address, IconLimit, prefix: false, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                if (icon is not null && IconRaster.ToSmallPng(icon.Value.Bytes) is { } png) return png;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { } // Optional lookup timed out.
        return null;
    }

    internal static bool IsWeb([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https" or "http", UserInfo.Length: 0, Host.Length: > 0 };

    private static List<Uri> IconLinks(string html, Uri document)
    {
        var addresses = new List<Uri>();
        var baseUri = document;
        bool haveBase = false;
        foreach (Match tag in HeadTags.Matches(html))
        {
            if (!tag.Groups["tag"].Success) continue;
            string? rel = null, href = null;
            foreach (Match attribute in Attributes.Matches(tag.Groups["attrs"].Value))
            {
                var name = attribute.Groups["name"].Value;
                if (name.Equals("rel", StringComparison.OrdinalIgnoreCase)) rel ??= attribute.Groups["value"].Value;
                if (name.Equals("href", StringComparison.OrdinalIgnoreCase))
                    href ??= WebUtility.HtmlDecode(attribute.Groups["value"].Value).Trim();
            }
            if (string.IsNullOrEmpty(href) || !Uri.TryCreate(baseUri, href, out var uri) || !IsWeb(uri)) continue;
            if (tag.Groups["tag"].Value.Equals("base", StringComparison.OrdinalIgnoreCase))
            {
                if (!haveBase) { baseUri = uri; haveBase = true; }
                continue;
            }
            if (rel is null || !rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Any(r => r.Equals("icon", StringComparison.OrdinalIgnoreCase) ||
                    r.Equals("apple-touch-icon", StringComparison.OrdinalIgnoreCase))) continue;
            if (uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || addresses.Contains(uri)) continue;
            addresses.Add(uri);
            if (addresses.Count == MaxLinks) break;
        }
        return addresses;
    }

    private static async Task<(Uri Address, byte[] Bytes)?> ReadAsync(HttpClient client, Uri address, int limit,
        bool prefix, CancellationToken token)
    {
        try
        {
            for (int redirects = 0; redirects <= 3; redirects++)
            {
                using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                var effective = response.RequestMessage?.RequestUri ?? address;
                if (!IsWeb(effective)) return null;
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { } location ||
                        !Uri.TryCreate(effective, location, out var next) || !IsWeb(next)) return null;
                    address = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode || (!prefix && response.Content.Headers.ContentLength > limit)) return null;
                using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var body = new MemoryStream();
                var buffer = new byte[8192];
                // HTML may be arbitrarily large: keep its prefix. For icons the entire file must fit.
                int remaining = prefix ? limit : limit + 1;
                while (remaining > 0)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token)
                        .ConfigureAwait(false);
                    if (count == 0) break;
                    body.Write(buffer, 0, count);
                    remaining -= count;
                }
                return body.Length > limit ? null : (effective, body.ToArray());
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { } // Try the next candidate.
        return null;
    }
}
