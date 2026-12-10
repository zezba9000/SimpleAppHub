using System.Text.Json;

namespace SimpleAppHub.Services;

internal static class HubRelease
{
    // Release tags and the title use major.minor.patch, without the assembly revision.
    internal static readonly Version Current = new(typeof(HubRelease).Assembly.GetName().Version!.ToString(3));

#if !BUILT_IN_UPDATES
    // Store builds only read release metadata. No asset, updater configuration or helper is needed.
    internal static async Task<Version?> CheckForNewerReleaseAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/zezba9000/SimpleAppHub/releases/latest");
        request.Headers.UserAgent.ParseAdd($"SimpleAppHub/{Current}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        return NewerStableVersion(json.RootElement, Current);
    }

    internal static Version? NewerStableVersion(JsonElement release, Version current)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !release.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
            !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
            return null;

        var text = tag.GetString()!;
        if (text.StartsWith('v')) text = text[1..];
        return Version.TryParse(text, out var latest) && latest.Build >= 0 && latest.Revision == -1 &&
            latest.ToString() == text && latest > current ? latest : null;
    }
#endif
}
