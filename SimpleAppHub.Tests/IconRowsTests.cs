using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;
using SkiaSharp;

namespace SimpleAppHub.Tests;

internal static class IconRowsTests
{
    public static Task RunAsync() => Task.Run(() =>
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("Hub-IconRows-");
            string root = Path.Combine(temp.FullName, "installs"), settings = Path.Combine(temp.FullName, "settings.json");
            string catalog = Path.Combine(temp.FullName, "catalog.json");
            File.WriteAllText(catalog, """
                {"apps":[
                  {"id":"with","name":"With art","publisher":"Demo","description":"","category":"Examples","repository":"https://github.com/demo/app","website":"https://paint.invalid/","versions":[]},
                  {"id":"without","name":"Without art","publisher":"Demo","description":"","category":"Examples","repository":"https://github.com/demo/blank","versions":[]}]}
                """);
            new HubSettings([catalog], [root], root, true) { BlenderEnabled = false, KritaEnabled = false }.Save(settings);
            string slot = Directory.CreateDirectory(Path.Combine(root, "Old", "1")).FullName;
            using var bitmap = new SKBitmap(32, 32);
            bitmap.Erase(SKColors.Red);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            byte[] pixels = png.ToArray();
            File.WriteAllBytes(Path.Combine(slot, "paint"), []);
            File.WriteAllBytes(Path.Combine(slot, "paint.png"), pixels);
            File.WriteAllText(Path.Combine(slot, InstallerFiles.Marker), """{"AppId":"old","Name":"Old","Version":"1","Launch":"paint"}""");
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int visits = 0;
            var icons = new Handler(async (uri, token) =>
            {
                if (uri.Host == "paint.invalid")
                {
                    if (uri.AbsolutePath == "/logo.png") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(pixels) };
                    Interlocked.Increment(ref visits);
                    await release.Task.WaitAsync(token);
                    return new(HttpStatusCode.OK) { Content = new StringContent("<link rel=icon href=/logo.png>") };
                }
                return new(HttpStatusCode.NotFound);
            });
            var window = TestHost.Window(settings, new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))), icons);
            var apps = window.FindControl<ListBox>("Apps")!;
            var pages = window.FindControl<TabControl>("Pages")!;
            var search = window.FindControl<TextBox>("Search")!;
            AppRowIcon? Row(ListBox box, string name) => box.GetVisualDescendants().OfType<AppRowIcon>().FirstOrDefault(c =>
                (c.DataContext is CatalogApp entry ? entry.App.Name : (c.DataContext as InstalledApp)?.Name) == name);
            static bool HasImage(AppRowIcon? icon) => icon?.Children.OfType<Image>().Single().Source != null;
            async Task Until(Func<bool> done)
            {
                while (true)
                {
                    window.UpdateLayout();
                    if (done()) return;
                    await Task.Delay(10, timeout.Token);
                }
            }
            try
            {
                window.Show();
                await Until(() => pages.IsEnabled && visits > 0 && Row(apps, "With art") != null);
                var link = apps.GetVisualDescendants().OfType<HyperlinkButton>()
                    .Single(b => b.DataContext is CatalogApp { App.Id: "with" });
                if (!link.IsEffectivelyVisible || link.NavigateUri != new Uri("https://paint.invalid/"))
                    throw new Exception("The website link did not point to the app's homepage.");
                search.Text = "Without art";
                await Until(() => apps.ItemCount == 1 && Row(apps, "Without art") != null);
                release.SetResult();
                if (HasImage(Row(apps, "Without art"))) throw new Exception("Unexpected artwork for a missing website.");
                search.Text = "";
                await Until(() => HasImage(Row(apps, "With art")));
                if (visits != 1 || HasImage(Row(apps, "Without art")))
                    throw new Exception("Recreating rows lost the shared favicon request or displayed it on the wrong row.");
                pages.SelectedIndex = 1;
                await Until(() => HasImage(Row(window.FindControl<ListBox>("Library")!, "Old")));
                return true;
            }
            finally { window.Close(); temp.Delete(true); }
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private sealed class Handler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request.RequestUri!, token);
    }
}
