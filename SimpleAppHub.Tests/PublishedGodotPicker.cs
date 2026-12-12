using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

// Opt-in live test: only the API rate limit is simulated. The catalog, web pages and
// asset links come from upstream, and the window starts with an empty user cache.
internal static class PublishedGodotPicker
{
    internal static Task RunAsync() => Task.Run(() =>
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("Hub-GodotPicker-");
            string settings = Path.Combine(temp.FullName, "settings.json"), root = Path.Combine(temp.FullName, "apps");
            new HubSettings([HubSettings.DefaultCatalog.AbsoluteUri], [root], root, true)
                { BlenderEnabled = false, KritaEnabled = false }.Save(settings);
            var http = new RateLimitApi();
            var window = TestHost.Window(settings, http);
            T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
            try
            {
                window.Show();
                Get<TextBox>("Search").Text = "Godot Engine";
                while (Get<ListBox>("Apps").SelectedItem is not CatalogApp { App.Id: "godotengine.godot" })
                    await Task.Delay(25, timeout.Token);
                var note = Get<TextBlock>("PackageNote");
                while (note.Text == "Loading versions…") await Task.Delay(25, timeout.Token);
                var versions = Get<ComboBox>("Versions");
                if (!Get<Button>("Install").IsEffectivelyEnabled || versions.SelectedItem is not AppVersion { Version: "latest" } ||
                    versions.ItemCount is < 2 or > 21 || Get<ComboBox>("Packages").SelectedItem is not AppPackage selected ||
                    selected.PortableLaunchPath is null || selected.PortableLaunchPath.Contains("{tag}") || http.Limits != 1)
                    throw new InvalidOperationException($"Godot is not installable after a rate limit: {note.Text}");
                Console.WriteLine($"Release picker: {string.Join(", ", versions.Items.Cast<AppVersion>().Select(v => v.Version))}");
                Console.WriteLine($"Install enabled: {selected.FileName} -> {selected.PortableLaunchPath}");
            }
            finally { window.Close(); temp.Delete(true); }
            return true;
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private sealed class RateLimitApi() : DelegatingHandler(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        internal int Limits;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath == "/repos/godotengine/godot-builds/releases")
            {
                Interlocked.Increment(ref Limits);
                var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
                limited.Headers.Add("X-RateLimit-Remaining", "0");
                return Task.FromResult(limited);
            }
            return base.SendAsync(request, token);
        }
    }
}
