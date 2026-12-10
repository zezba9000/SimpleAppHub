using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class PluginPageTests
{
    public static Task RunAsync() => Task.Run(() =>
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("Hub-PluginPage-");
            string root = Path.Combine(temp.FullName, "apps");
            string settings = Path.Combine(temp.FullName, "settings.json");
            new HubSettings([], [root], root, true).Save(settings);
            string zip = Path.Combine(temp.FullName, "example.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                var dll = typeof(GreetingPlugin.GreetingSource).Assembly.Location;
                archive.CreateEntryFromFile(dll, Path.GetFileName(dll));
                archive.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, "plugin.json"), "plugin.json");
            }

            MainWindow NewWindow() => TestHost.Window(settings, new Offline());
            var window = NewWindow();
            T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name)
            {
                var button = Get<Button>(name);
                if (!button.IsEffectivelyEnabled) throw new Exception($"{name} disabled: {Get<TextBlock>("Status").Text}");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            async Task Ready()
            {
                while (!Get<TabControl>("Pages").IsEnabled) await Task.Delay(10, timeout.Token);
            }
            IEnumerable<CatalogApp> GreetingApps() => Get<ListBox>("Apps").Items.Cast<CatalogApp>()
                .Where(e => e.Feed.Key == "plugin:example.greeting");
            try
            {
                window.Show();
                await Ready();
                Get<TabControl>("Pages").SelectedIndex = 3;
                Get<TextBox>("PluginPath").Text = zip;
                Dispatcher.UIThread.RunJobs();
                Click("InstallPlugin");
                await Ready();
                if (GreetingApps().Single().App.Description != "Hello from a plugin!") throw new Exception("Missing default plugin setting");
                var field = Get<StackPanel>("PluginFields").Children.OfType<TextBox>().Single();
                field.Text = "Saved greeting";
                Click("SavePluginSettings");
                await Ready();
                if (GreetingApps().Single().App.Description != "Saved greeting") throw new Exception("Settings did not refresh the source");

                window.Close();
                window = NewWindow();
                window.Show();
                await Ready();
                var entry = GreetingApps().Single();
                if (entry.App.Description != "Saved greeting") throw new Exception("Settings were not applied before loading the source on restart");
                Get<ListBox>("Apps").SelectedItem = entry;
                Click("Install");
                await Ready();
                var installed = TestHost.Installer(temp.FullName).ListInstalled(root).Single();
                if (installed.CatalogKey != entry.Feed.Key || !File.ReadAllText(installed.LaunchFile).Contains("Saved greeting"))
                    throw new Exception("Plugin package installed with wrong source or contents");

                Get<TabControl>("Pages").SelectedIndex = 3;
                var list = Get<ListBox>("PluginList");
                list.SelectedItem = list.Items.Cast<object>().Single(p => p.ToString() == "Greeting guide");
                Click("RemovePlugin");
                window.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Remove"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Ready();
                if (GreetingApps().Any() || !File.Exists(installed.LaunchFile)) throw new Exception("Removing the plugin also removed its app or left a stale feed");
                window.Close();
                window = NewWindow();
                window.Show();
                await Ready();
                if (GreetingApps().Any()) throw new Exception("Removed plugin reappeared after restart");
                string customZip = Path.Combine(temp.FullName, "custom-page.zip");
                using (var archive = ZipFile.Open(customZip, ZipArchiveMode.Create))
                {
                    var assembly = typeof(CustomPagePlugin).Assembly.Location;
                    archive.CreateEntryFromFile(assembly, Path.GetFileName(assembly));
                    using var manifest = archive.CreateEntry("plugin.json").Open();
                    JsonSerializer.Serialize(manifest, new { id = "test.custom-page", name = "Custom page", assembly = Path.GetFileName(assembly), type = typeof(CustomPagePlugin).FullName });
                }
                Get<TabControl>("Pages").SelectedIndex = 3;
                Get<TextBox>("PluginPath").Text = customZip;
                Dispatcher.UIThread.RunJobs();
                Click("InstallPlugin");
                await Ready();
                var custom = Get<StackPanel>("PluginFields").Children.OfType<Button>().Single();
                custom.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Click("SavePluginSettings");
                await Ready();
                if (HubSettings.Load(settings).PluginValues["test.custom-page"]["style"] != "compact")
                    throw new Exception("Custom Avalonia settings page did not save its draft");
                return true;
            }
            finally { window.Close(); temp.Delete(true); }
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

public sealed class CustomPagePlugin : IPlugin, IPluginSettingsPage<Button>
{
    public string Id => "test.custom-page";
    public string Name => "Custom page";
    public IReadOnlyList<PluginSetting> Settings => [new("style", "Style", "normal")];
    public void ApplySettings(IReadOnlyDictionary<string, string> values) { }
    public Button CreateSettingsPage(IDictionary<string, string> draft)
    {
        var button = new Button { Content = "Use compact layout" };
        button.Click += (_, _) => draft["style"] = "compact";
        return button;
    }
}
