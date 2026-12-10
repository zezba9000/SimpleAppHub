using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class KritaPageTests
{
    public static Task RunAsync() => Task.Run(() =>
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("Hub-Krita-UI-");
            string settings = Path.Combine(temp.FullName, "settings.json"), root = Path.Combine(temp.FullName, "apps");
            new HubSettings([], [root], root, true) { BlenderEnabled = false, CodeReposEnabled = false }.Save(settings);
            MainWindow NewWindow() => TestHost.Window(settings, new Kde());
            var window = NewWindow();
            T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
            async Task Until(Func<bool> done) { while (!done()) await Task.Delay(10, timeout.Token); }
            void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void SelectPlugin()
            {
                Get<TabControl>("Pages").SelectedIndex = 3;
                var list = Get<ListBox>("PluginList");
                list.SelectedItem = list.Items.Single(item => item!.ToString()!.StartsWith("Krita (built-in,"));
            }
            try
            {
                window.Show();
                var versions = Get<ComboBox>("Versions");
                await Until(() => versions.SelectedItem is AppVersion { Version: "latest" } && Get<Button>("Install").IsEnabled);
                versions.SelectedItem = versions.Items.Cast<AppVersion>().Single(v => v.Version == "6.0.5");
                Click("Install");
                if (window.OwnedWindows.SingleOrDefault() is { } warning)
                {
                    // The fixture only publishes x64, which must remain installable on ARM.
                    warning.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Continue"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                await Until(() => Get<ListBox>("Library").ItemCount == 1 && Get<TabControl>("Pages").IsEnabled);
                var installed = (InstalledApp)Get<ListBox>("Library").Items[0]!;
                if (installed.AppId != "krita" || installed.CatalogKey != "plugin:krita" || !File.Exists(installed.LaunchFile))
                    throw new Exception("Krita was not installed from its built-in source");
                SelectPlugin();
                Click("ToggleBuiltIn");
                window.Close();
                window = NewWindow();
                window.Show();
                await Until(() => Get<ListBox>("Library").ItemCount == 1 && Get<TabControl>("Pages").IsEnabled);
                if (Get<ListBox>("Apps").ItemCount != 0 || !Equals(installed, Get<ListBox>("Library").Items[0]))
                    throw new Exception("Disabling Krita lost ownership of the installed version or left its catalog active");
                SelectPlugin();
                Click("ToggleBuiltIn");
                versions = Get<ComboBox>("Versions");
                await Until(() => versions.Items.Cast<AppVersion>().Any(v => v.Version == "6.0.5"));
                versions.SelectedItem = versions.Items.Cast<AppVersion>().Single(v => v.Version == "6.0.5");
                await Until(() => Get<Button>("Repair").IsEnabled);
                return true;
            }
            finally { window.Close(); temp.Delete(true); }
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private sealed class Kde : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            const string zip = "krita-x64-6.0.5.zip", image = "krita-6.0.5-x86_64.AppImage";
            HttpContent? content = req.RequestUri!.AbsolutePath switch
            {
                "/stable/krita/" => Html("6.0.5/"),
                "/stable/krita/6.0.5/" => Html("krita-x64-6.0.5-setup.exe", "krita-x64-6.0.5-dbg.zip", zip, image),
                "/stable/krita/6.0.5/" + zip => new ByteArrayContent(HubFixture.Zip(("krita-x64-6.0.5/bin/krita.exe", "fixture"))),
                "/stable/krita/6.0.5/" + image => new ByteArrayContent([.. Convert.FromHexString("7F454C46020101004149020000000000"), .. new byte[128]]),
                "/Attic/krita/" or "/unstable/krita/" => Html("../"),
                _ => null
            };
            return Task.FromResult(new HttpResponseMessage(content is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = content });
        }

        private static StringContent Html(params string[] names) =>
            new(string.Join('\n', names.Prepend("../").Select(name => $"<a href=\"{name}\">{name}</a>")));
    }
}
