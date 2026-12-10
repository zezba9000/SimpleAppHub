using System.Text.Json;
using SimpleAppHub.Plugin.CodeRepos;

namespace SimpleAppHub.Tests;

internal static class CatalogWebsiteTests
{
    public static async Task RunAsync()
    {
        var path = Path.GetTempFileName();
        try
        {
            var feed = new Uri(path);
            using var client = new HttpClient(new NoNetwork());
            var source = new CodeReposSource(client, feed);
            await File.WriteAllTextAsync(path, """
                {"apps":[
                  {"repository":"https://github.com/example/tool","website":"https://tool.example.org/docs#home","iconUrl":"https://tool.example.org/logo.png"},
                  {"repository":"https://gitlab.com/example/legacy"},
                  {"repository":"https://github.com/example/no-site","website":null},
                  {"id":"guide","name":"Guide","publisher":"Example","category":"Help","description":"",
                   "repository":"https://example.org/source","website":"http://guide.example.org:8080/",
                   "versions":[{"version":"1","channel":"Release","packages":["macosX-x64.zip","linuxX-x64.zip","winX-x64.zip"]}]}
                ]}
                """);
            var apps = await source.GetCatalogAsync();
            var pointer = apps.Single(a => a.Id == "github.com/example/tool");
            if (pointer.Repository != new Uri("https://github.com/example/tool") ||
                pointer.Website != new Uri("https://tool.example.org/docs#home") || pointer.IconUrl != new Uri("https://tool.example.org/logo.png"))
                throw new InvalidOperationException("The pointer website must not replace its repository or default ID.");
            if (apps.Single(a => a.Name == "legacy").Website != null || apps.Single(a => a.Name == "no-site").Website != null)
                throw new InvalidOperationException("An omitted or null website must stay absent.");

            var guide = apps.Single(a => a.Id == "guide");
            var package = (await source.GetVersionsAsync(guide)).Single().Packages.Single();
            if (guide.Repository != new Uri("https://example.org/source") || guide.Website != new Uri("http://guide.example.org:8080/") ||
                package.DownloadUri != new Uri(feed, package.FileName))
                throw new InvalidOperationException("The explicit website must not change offline package resolution.");

            foreach (var invalid in new object[] { 42, false, "", "docs/home", "//tool.example.org/",
                "https://", "https:///home", "file:///guide.html", "ftp://tool.example.org/", "javascript:void(0)",
                "http://user@tool.example.org/", "https://user:password@tool.example.org/" })
            {
                var json = JsonSerializer.Serialize(new { apps = new[] { new { repository = "https://github.com/example/tool", website = invalid } } });
                await File.WriteAllTextAsync(path, json);
                try { await source.RefreshCatalogAsync(); }
                catch (InvalidDataException ex) when (ex.Message.Contains("$.apps[0].website", StringComparison.Ordinal)) { continue; }
                throw new InvalidOperationException($"Expected an invalid website diagnostic for '{invalid}'.");
            }
        }
        finally { File.Delete(path); }
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException($"Unexpected request for local catalog: {request.RequestUri}");
    }
}
