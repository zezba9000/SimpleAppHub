using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class BuiltInPluginTests
{
    public static Task RunAsync() => Task.Run(() =>
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("Hub-BuiltIns-");
            string settings = Path.Combine(temp.FullName, "settings.json"), root = Path.Combine(temp.FullName, "apps");
            Uri local = new(DesktopCatalogFixture.WriteMapped(temp.FullName));
            string[] addresses = [local.AbsoluteUri, "https://example.test/one.json", "https://example.test/two.json"];
            // Older "remove Blender" settings already meant disabled; CodeReposEnabled didn't exist.
            File.WriteAllText(settings, System.Text.Json.JsonSerializer.Serialize(new
                { Catalogs = addresses, Roots = new[] { root }, ActiveRoot = root, DefaultCatalogSeeded = true, BlenderEnabled = false }));
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int catalogRequests = 0, cancelled = 0;
            MainWindow NewWindow() => TestHost.Window(settings, new Handler(async (request, token) =>
            {
                if (request.RequestUri?.Host != "example.test") return new(HttpStatusCode.ServiceUnavailable);
                Interlocked.Increment(ref catalogRequests);
                try { await stalled.Task.WaitAsync(token); }
                catch (OperationCanceledException) { Interlocked.Increment(ref cancelled); throw; }
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"apps\":[]}") };
            }));
            var window = NewWindow();
            T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            async Task Until(Func<bool> done) { while (!done()) await Task.Delay(10, timeout.Token); }
            IEnumerable<CatalogApp> Apps() => Get<ListBox>("Apps").Items.Cast<CatalogApp>();
            void SelectLocalPin()
            {
                var apps = Get<ListBox>("Apps");
                apps.SelectedItem = Apps().Single(e => e.Feed.Address == local);
                var versions = Get<ComboBox>("Versions");
                versions.SelectedItem = versions.Items.Cast<AppVersion>().Single(v => v.Version == "1.0");
            }
            void SelectCodeRepos()
            {
                Get<TabControl>("Pages").SelectedIndex = 3;
                var list = Get<ListBox>("PluginList");
                list.SelectedItem = list.Items.Single(item => item!.ToString()!.StartsWith("Code Repos (built-in,"));
                if (Get<Button>("RemovePlugin").IsVisible || !Get<Button>("ToggleBuiltIn").IsEffectivelyVisible)
                    throw new Exception("Code Repos should only offer Enable/Disable");
            }
            try
            {
                window.Show();
                await Until(() => catalogRequests == 2 && Get<TabControl>("Pages").IsEnabled && Apps().Any(e => e.Feed.Address == local));
                SelectLocalPin();
                if (!Get<Button>("Install").IsEffectivelyEnabled) throw new Exception("Local catalog app cannot be installed");
                Click("Install");
                if (window.OwnedWindows.SingleOrDefault() is { } warning)
                    warning.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Continue"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => Get<ListBox>("Library").ItemCount == 1 && Get<TabControl>("Pages").IsEnabled);
                var installed = (InstalledApp)Get<ListBox>("Library").Items[0]!;
                SelectCodeRepos();
                Click("RemovePlugin");
                if (window.OwnedWindows.Count != 0) throw new Exception("Built-in plugin removal was not guarded");
                Click("ToggleBuiltIn");
                await Until(() => cancelled == 2);
                var saved = HubSettings.Load(settings);
                if (saved.CodeReposEnabled || saved.BlenderEnabled || !saved.Catalogs.SequenceEqual(addresses) ||
                    !Apps().Select(e => e.Feed.Key).SequenceEqual(["plugin:krita"]) || !File.Exists(installed.LaunchFile))
                    throw new Exception("Disabling Code Repos lost configuration, left results or changed the installation");
                window.Close();
                window = NewWindow();
                window.Show();
                await Until(() => Get<ListBox>("Library").ItemCount == 1 && Get<TabControl>("Pages").IsEnabled);
                SelectCodeRepos();
                if (catalogRequests != 2 || !Apps().Select(e => e.Feed.Key).SequenceEqual(["plugin:krita"]) || !Get<TextBlock>("CatalogsDisabledNotice").IsVisible ||
                    !Equals(Get<Button>("ToggleBuiltIn").Content, "Enable plugin"))
                    throw new Exception("Disabled JSON sources were loaded at startup");
                Click("ToggleBuiltIn");
                await Until(() => catalogRequests == 4 && Apps().Any(e => e.Feed.Address == local));
                stalled.SetResult();
                await Until(() => Get<ListBox>("CatalogList").Items.Cast<CatalogFeed>().All(f => !f.IsLoading));
                SelectLocalPin();
                var restoredAddresses = Get<ListBox>("CatalogList").Items.Cast<CatalogFeed>()
                    .Where(f => !f.IsSample).Select(f => f.Address.AbsoluteUri);
                if (!restoredAddresses.SequenceEqual(addresses) || !HubSettings.Load(settings).CodeReposEnabled ||
                    !Get<Button>("Repair").IsEnabled || !Get<Border>("CatalogControls").IsVisible)
                    throw new Exception("Re-enabling Code Repos did not restore saved catalogs and installation ownership");
                return true;
            }
            finally { window.Close(); temp.Delete(true); }
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}
