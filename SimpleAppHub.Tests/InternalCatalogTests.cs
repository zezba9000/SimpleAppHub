using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class InternalCatalogTests
{
    public static Task RunAsync() => Task.Run(() =>
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        session.Dispatch(async () =>
        {
            using var fixture = new HubFixture();
            var settings = Path.Combine(fixture.DirectoryPath, "settings.json");
            new HubSettings([HubSettings.SampleCatalog.LocalPath, HubSettings.DefaultCatalog.AbsoluteUri],
                [fixture.Root], fixture.Root, true) { BlenderEnabled = false, KritaEnabled = false }.Save(settings);
            // An install made by a development build must remain manageable after switching builds.
            var request = await fixture.RequestAsync("1.0");
            await fixture.NewInstaller().InstallAsync(request with
                { App = request.App with { Id = "simpleapphub.testapp", Name = "Existing TestApp" } }, fixture.Source);
            var window = TestHost.Window(settings, new CatalogServer());
            T Get<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Check(bool success, string message) { if (!success) throw new InvalidOperationException(message); }
            try
            {
                window.Show();
                Get<TabControl>("Pages").SelectedIndex = 2;
                var catalogs = Get<ListBox>("CatalogList");
                async Task CheckLoaded()
                {
                    while (!catalogs.Items.Cast<CatalogFeed>().Any(f => f.Address == HubSettings.DefaultCatalog && f.Apps.Count > 0))
                        await Task.Delay(10, timeout.Token);
                    var ids = Get<ListBox>("Apps").Items.Cast<CatalogApp>().Select(e => e.App.Id).ToArray();
#if DEBUG
                    Check(catalogs.ItemCount == 2 && catalogs.Items.Cast<CatalogFeed>().Count(f => f.IsSample) == 1 &&
                        ids.Contains("simpleapphub.welcome") && ids.Contains("SimpleAppHub.TestApp"), "Debug lost its internal catalogs.");
#else
                    Check(catalogs.ItemCount == 1 && catalogs.Items.Cast<CatalogFeed>().All(f => !f.IsSample) &&
                        ids.SequenceEqual(["example.real"]), "Release exposed a sample source or an internal app, or hid a public app.");
#endif
                    Check(ids.Contains("example.real"), "An unrelated app with the same display name disappeared.");
                }
                await CheckLoaded();
                Check(Get<ListBox>("Library").ItemCount == 1, "Filtering the catalog hid an existing install.");
                catalogs.SelectedItem = catalogs.Items.Cast<CatalogFeed>().Single(f => f.Address == HubSettings.DefaultCatalog);
                Click("RemoveCatalog");
                Check(!catalogs.Items.Cast<CatalogFeed>().Any(f => !f.IsSample) && Get<Button>("RestoreDefaultCatalog").IsVisible &&
                    HubSettings.Load(settings).Catalogs.Length == 0, "Removing the last configured catalog failed.");
                Click("RestoreDefaultCatalog");
                await CheckLoaded();
                return true;
            }
            finally { window.Close(); }
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private sealed class CatalogServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(request.RequestUri == HubSettings.DefaultCatalog ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"apps":[
                      {"id":"SimpleAppHub.TestApp","name":"Dev fixture","repository":"https://github.com/example/test"},
                      {"repository":"https://github.com/zezba9000/SimpleAppHub.TestApp"},
                      {"id":"simpleapphub.welcome","name":"Guide mirror","repository":"https://github.com/example/guide"},
                      {"id":"example.real","name":"SimpleAppHub.TestApp","repository":"https://github.com/example/real"}
                    ]}
                    """)
            } : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
