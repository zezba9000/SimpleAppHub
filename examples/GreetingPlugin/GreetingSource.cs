using System.IO.Compression;
using System.Net;
using SimpleAppHub.Plugin;

namespace GreetingPlugin;

// A complete offline source. No Avalonia or desktop host reference is needed.
public sealed class GreetingSource : IAppSourcePlugin, IPluginSettings
{
    private static readonly Uri ProjectPage = new("https://github.com/zezba9000/SimpleAppHub");
    public string Id => "example.greeting";
    public string Name => "Greeting guide";
    public IReadOnlyList<PluginSetting> Settings { get; } = [new("greeting", "Greeting", "Hello from a plugin!")];
    private string _greeting = "";

    public void ApplySettings(IReadOnlyDictionary<string, string> values) => _greeting = values["greeting"];

    public Task<IReadOnlyList<AppInfo>> GetCatalogAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AppInfo>>([new("example.greeting.guide", "Greeting Guide", "Example", "Guides",
            _greeting, ProjectPage) { Website = ProjectPage }]);

    public Task<IReadOnlyList<AppVersion>> GetVersionsAsync(AppInfo app, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AppVersion>>([new("1.0", ReleaseChannel.Release,
            [new("guide.zip", new Uri("greeting:guide"), null)])]);

    public Task<Stream> OpenPackageAsync(AppPackage package, CancellationToken cancellationToken = default)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("metadata.xml", "<metadata><launch>guide.html</launch></metadata>");
            Write("guide.html", $"<!doctype html><title>Greeting guide</title><p>{WebUtility.HtmlEncode(_greeting)}</p>");
            void Write(string name, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        stream.Position = 0;
        return Task.FromResult<Stream>(stream);
    }
}
