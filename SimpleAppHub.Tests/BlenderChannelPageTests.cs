using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class BlenderChannelPageTests
{
    public static Task RunAsync() => Task.Run(() =>
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("Hub-BlenderChannel-");
            string settings = Path.Combine(temp.FullName, "settings.json"), root = Path.Combine(temp.FullName, "apps");
            new HubSettings([], [root], root, true) { CodeReposEnabled = false }.Save(settings);
            var server = new Builds();
            var window = TestHost.Window(settings, server);
            T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
            async Task Until(Func<bool> done) { while (!done()) await Task.Delay(10, timeout.Token); }
            try
            {
                window.Show();
                await Until(() => server.StableStarted && Get<TabControl>("Pages").IsEnabled);
                if (server.BetaRequests != 0) throw new Exception("Release selection contacted the beta service");
                Get<ComboBox>("Channels").SelectedItem = ReleaseChannel.Beta;
                await Until(() => Get<ComboBox>("Versions").SelectedItem is AppVersion { Version: "latest", Channel: ReleaseChannel.Beta });
                if (!Get<Button>("Install").IsEnabled || server.BetaRequests == 0) throw new Exception("Beta channel did not offer a portable build");
                Get<ComboBox>("Channels").SelectedItem = ReleaseChannel.Testing;
                server.ReleaseListing.TrySetResult();
                await Until(() => !server.StablePending);
                if (Get<Button>("Install").IsEnabled || Get<ComboBox>("Versions").ItemCount != 0)
                    throw new Exception("A stale version lookup repopulated a different channel");
                Get<ComboBox>("Channels").SelectedItem = ReleaseChannel.Release;
                var versions = Get<ComboBox>("Versions");
                await Until(() => versions.SelectedItem is AppVersion { Version: "latest", Channel: ReleaseChannel.Release });
                if (!versions.Items.Cast<AppVersion>().Select(v => v.Version).SequenceEqual(["latest", "5.3.0"]))
                    throw new Exception("Release channel should offer Latest followed by its published build");
                return true;
            }
            finally { server.ReleaseListing.TrySetResult(); window.Close(); temp.Delete(true); }
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private sealed class Builds : HttpMessageHandler
    {
        public readonly TaskCompletionSource ReleaseListing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool StableStarted, StablePending;
        public int BetaRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            var os = OperatingSystem.IsWindows() ? "windows" : "linux";
            var arch = os == "windows" ? "amd64" : "x86_64";
            var ext = os == "windows" ? "zip" : "tar.xz";
            if (url.Host == "builder.blender.org")
            {
                Interlocked.Increment(ref BetaRequests);
                const string hash = "7e7c173d45c8";
                string name = $"blender-5.3.0-beta+v53.{hash}-{os}.{arch}-release.{ext}";
                return Ok(JsonSerializer.Serialize(new[] { new { app = "Blender", version = "5.3.0", risk_id = "beta",
                    release_cycle = "beta", branch = "v53", patch = "", hash, bitness = 64, file_mtime = 1793761867,
                    file_size = 424651964, file_name = name, file_extension = ext.Split('.').Last(),
                    platform = os, architecture = arch, url = "https://cdn.builder.blender.org" + url.AbsolutePath + name } }));
            }
            if (url.Host != "download.blender.org") return new(HttpStatusCode.ServiceUnavailable);
            if (url.AbsolutePath == "/release/")
            {
                StablePending = StableStarted = true;
                // Simulate a remote response already in flight when the user changes channel.
                try { await ReleaseListing.Task; }
                finally { StablePending = false; }
                return Ok("<a href=\"Blender5.3/\">5.3</a>");
            }
            return Ok($"<a href=\"blender-5.3.0-{os}-x64.{ext}\">archive</a>");
        }
        private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }
}
