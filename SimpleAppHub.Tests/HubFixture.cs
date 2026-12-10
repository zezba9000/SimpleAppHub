using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;

namespace SimpleAppHub.Tests;

// Exercise the real source plugin, including its URL resolution and stream handling.
// The HttpClient has no network transport: even an unexpected URL cannot leave the process.
internal sealed class HubFixture : IDisposable
{
    public static readonly Uri CatalogUri = new("https://fixtures.invalid/store/catalog.json");
    public const string Metadata = "<metadata><launch>readme.txt</launch></metadata>";
    public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("SimpleAppHub-tests-").FullName;
    public string Root => Path.Combine(DirectoryPath, "apps");
    public string ForeignPackage => OperatingSystem.IsWindows() ? "linuxX-x64.zip" : "winX-x64.zip";
    public IAppSourcePlugin Source { get; }
    private readonly FixtureHandler handler = new();
    private readonly HttpClient client;

    public HubFixture()
    {
        Directory.CreateDirectory(Root);
        client = new HttpClient(handler);
        Source = new CodeReposSource(client, CatalogUri);
        var catalog = new
        {
            apps = new[] { new
            {
                id = "demo", name = "Demo", publisher = "p", category = "c", description = "d",
                repository = "https://github.com/org/repo",
                versions = new[] { ("2.0", "Beta"), ("1.0", "Release") }.Select(release => new
                {
                    version = release.Item1, channel = release.Item2,
                    packages = new[] { $"packages/{release.Item1}/winX-x64.zip", $"packages/{release.Item1}/linuxX-x64.zip" }
                })
            } }
        };
        handler.Set(CatalogUri, JsonSerializer.SerializeToUtf8Bytes(catalog), "application/json");
        SetPackage("1.0", PortableZip("one"));
        SetPackage("2.0", PortableZip("two"));
    }

    public Uri AssetUri(string version, string fileName) => new(CatalogUri, $"packages/{version}/{fileName}");

    public void SetPackage(string version, byte[] bytes)
    {
        foreach (var fileName in new[] { "winX-x64.zip", "linuxX-x64.zip" })
            handler.Set(AssetUri(version, fileName), bytes, "application/zip");
    }

    public async Task<InstallRequest> RequestAsync(string version)
    {
        var app = (await Source.GetCatalogAsync()).Single();
        var release = (await Source.GetVersionsAsync(app)).Single(v => v.Version == version);
        return new InstallRequest(app, release, release.Packages.Single(p => p.FileName == ForeignPackage), Root);
    }

    public string VersionDirectory(string version) => Path.Combine(Root, "Demo", version);
    public string Readme(string version) => Path.Combine(VersionDirectory(version), "readme.txt");

    public static byte[] PortableZip(string content) => Zip(("metadata.xml", Metadata), ("readme.txt", content));

    public static byte[] Zip(params (string Name, string Contents)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, contents) in files)
            {
                using var output = archive.CreateEntry(name).Open();
                output.Write(Encoding.UTF8.GetBytes(contents));
            }
        }
        return buffer.ToArray();
    }

    public void Dispose()
    {
        client.Dispose();
        Directory.Delete(DirectoryPath, recursive: true);
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        private readonly Dictionary<Uri, (byte[] Bytes, string Type)> routes = new();

        public void Set(Uri uri, byte[] bytes, string type) => routes[uri] = (bytes, type);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.RequestUri is null || !routes.TryGetValue(request.RequestUri, out var route))
                throw new InvalidOperationException($"Unexpected fixture request: {request.Method} {request.RequestUri}");
            var content = new ByteArrayContent(route.Bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(route.Type);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
