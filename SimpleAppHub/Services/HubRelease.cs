using System.Net;

namespace SimpleAppHub.Services;

internal static class HubRelease
{
    // Release tags and the title use major.minor.patch, without the assembly revision.
    internal static readonly Version Current = new(typeof(HubRelease).Assembly.GetName().Version!.ToString(3));

#if !BUILT_IN_UPDATES
    private const string Releases = "https://github.com/zezba9000/SimpleAppHub/releases/";

    // GitHub redirects /latest to the published stable release. HEAD needs neither REST quota nor a response body.
    internal static async Task<Version?> CheckForNewerReleaseAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, Releases + "latest");
        request.Headers.UserAgent.ParseAdd($"SimpleAppHub/{Current}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        return NewerStableVersion(response, Current);
    }

    internal static Version? NewerStableVersion(HttpResponseMessage response, Version current)
    {
        const string tagPrefix = Releases + "tag/";
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true } uri ||
            !uri.AbsoluteUri.StartsWith(tagPrefix, StringComparison.Ordinal))
            return null;

        var text = uri.AbsoluteUri[tagPrefix.Length..];
        if (text.StartsWith('v')) text = text[1..];
        return Version.TryParse(text, out var latest) && latest.Build >= 0 && latest.Revision == -1 &&
            latest.ToString() == text && latest > current ? latest : null;
    }
#endif
}
