using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class LatestPageTests
{
    public static Task RunAsync() => Task.Run(() =>
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("Hub-Latest-UI-");
            string first = Path.Combine(temp.FullName, "first"), second = Path.Combine(temp.FullName, "second");
            string live = Path.Combine(temp.FullName, "live.json"), dead = Path.Combine(temp.FullName, "dead.json");
            string settings = Path.Combine(temp.FullName, "settings.json");
            // Both catalogs have an Editor with the same ID. Removing its source must never
            // update it from the other catalog, even though its channel and package target match.
            WriteCatalog(dead, ("Editor", "1.0", "Beta"));
            void Publish(string beta, string companion) => WriteCatalog(live,
                ("Editor", "9.0", "Release"), ("Editor", beta, "Beta"), ("Companion", companion, "Release"));
            Publish("1.0", "1.0");
            new HubSettings([dead, live], [first, second], first, true)
                { BlenderEnabled = false, KritaEnabled = false }.Save(settings);
            var downloads = new ConcurrentQueue<string>();
            MainWindow NewWindow() => TestHost.Window(settings, new Packages(downloads));
            var window = NewWindow();
            T Get<T>(string name) where T : Control => window.FindControl<T>(name) ?? throw new Exception($"Missing {name}");
            TabControl Pages() => Get<TabControl>("Pages");
            ListBox Library() => Get<ListBox>("Library");
            string Status() => Get<TextBlock>("Status").Text ?? "";
            void Check(bool success, string message)
            {
                if (!success) throw new Exception($"{message}. Hub status: {Status()}");
            }
            async Task Ready()
            {
                while (!Pages().IsEnabled) await Task.Delay(10, timeout.Token);
            }
            async Task ClickAsync(Button button)
            {
                Check(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, $"{button.Content} is not available");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Ready();
            }
            async Task SelectRoot(string root)
            {
                Get<ComboBox>("Location").SelectedItem = root;
                await Ready();
                Check(HubSettings.Load(settings).ActiveRoot == root, $"Did not select root {root}");
            }
            void SelectCatalog(string catalog, string name, ReleaseChannel channel)
            {
                Pages().SelectedIndex = 0;
                var apps = Get<ListBox>("Apps");
                apps.SelectedItem = apps.Items.Cast<CatalogApp>().Single(e => e.Feed.Address.LocalPath == catalog && e.App.Name == name);
                Get<ComboBox>("Channels").SelectedItem = channel;
            }
            async Task InstallDefault(string catalog, string name, ReleaseChannel channel)
            {
                SelectCatalog(catalog, name, channel);
                var versions = Get<ComboBox>("Versions");
                Check(versions.SelectedIndex == 0 && versions.SelectedItem is AppVersion { Version: "latest" } v && v.Channel == channel
                    && versions.Items.Cast<AppVersion>().Select(v => v.Version).SequenceEqual(["latest", "1.0"]),
                    $"Expected latest followed by the concrete {name} {channel} version");
                await ClickAsync(Get<Button>("Install"));
            }
            InstalledApp Row(string name, bool tracked) =>
                Library().Items.Cast<InstalledApp>().Single(i => i.Name == name && i.IsLatest == tracked);
            Button RowButton(InstalledApp row, string action)
            {
                window.UpdateLayout();
                return Library().GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, action) && Equals(b.DataContext, row));
            }
            async Task Remove(Button button, InstalledApp row, bool confirm)
            {
                window.UpdateLayout();
                Check(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "Uninstall is not available");
                if (confirm)
                {
                    var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(center, MouseButton.Left);
                    window.MouseUp(center, MouseButton.Left);
                }
                else // Activate the row button without allowing pointer selection to choose the target.
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var dialog = window.OwnedWindows.Single();
                string slot = row.IsLatest ? $"{row.FolderName} ({row.Version})" : $"{row.Version} (pinned)";
                string target = $"{row.Name} {slot} from {row.Root}";
                Check(dialog.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text?.Contains(target) == true),
                    $"Confirmation did not identify {target}");
                dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, confirm ? "Uninstall" : "Cancel"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Ready();
                Check(Status().Contains(target) && Status().StartsWith(confirm ? "Removed" : "Canceled"), "Incorrect uninstall status");
            }
            string CheckInstall(InstalledApp row, string root, string folder, string version, ReleaseChannel? channel, string source)
            {
                string dir = Path.Combine(root, row.Name, folder);
                string marker = File.ReadAllText(Path.Combine(dir, InstallerFiles.Marker));
                using var owner = JsonDocument.Parse(marker);
                Check(row.Root == root && row.Version == version && row.TrackedChannel == channel && row.FolderName == folder &&
                    owner.RootElement.GetProperty("Version").GetString() == version &&
                    row.LaunchFile == Path.Combine(dir, "readme.txt") && File.ReadAllText(row.LaunchFile) == $"{source}/{row.Name}/{version}",
                    $"Wrong installed row, marker or payload for {dir}");
                return marker;
            }
            try
            {
                window.Width = window.MinWidth;
                window.Show();
                await Ready();
                await InstallDefault(dead, "Editor", ReleaseChannel.Beta);
                string deadMarker = CheckInstall(Row("Editor", true), first, "latest-beta", "1.0", ReleaseChannel.Beta, "dead");
                await InstallDefault(live, "Companion", ReleaseChannel.Release);
                CheckInstall(Row("Companion", true), first, "latest", "1.0", ReleaseChannel.Release, "live");
                await SelectRoot(second);
                await InstallDefault(live, "Editor", ReleaseChannel.Beta);
                CheckInstall(Row("Editor", true), second, "latest-beta", "1.0", ReleaseChannel.Beta, "live");
                var versions = Get<ComboBox>("Versions");
                versions.SelectedItem = versions.Items.Cast<AppVersion>().Single(v => v.Version == "1.0");
                await ClickAsync(Get<Button>("Install"));
                // Same app, source, root and concrete version: only the selected slot differs.
                var catalogRemove = Get<Button>("CatalogUninstall");
                var pin = Row("Editor", false);
                var track = Row("Editor", true);
                Library().SelectedItem = track;
                await Remove(catalogRemove, pin, confirm: false);
                Pages().SelectedIndex = 1;
                await Remove(RowButton(pin, "Uninstall"), pin, confirm: false);
                Check(Equals(Library().SelectedItem, track) && File.Exists(pin.LaunchFile) && File.Exists(track.LaunchFile),
                    "Cancel on a nonselected pin changed the selection or removed a slot");
                await Remove(RowButton(pin, "Uninstall"), pin, confirm: true);
                Check(Library().Items.Cast<InstalledApp>().Single() == track && !Directory.Exists(Path.GetDirectoryName(pin.LaunchFile)!),
                    "Removing the nonselected pin affected the tracked copy");
                Pages().SelectedIndex = 0;
                Check(!catalogRemove.IsVisible && Get<Button>("Install").IsEnabled, "Removed pin still offered Uninstall");
                versions.SelectedIndex = 0;
                Check(catalogRemove.IsEffectivelyVisible, "Installed latest slot did not offer Uninstall");
                versions.SelectedIndex = 1;
                await ClickAsync(Get<Button>("Install"));
                string pinnedMarker = CheckInstall(Row("Editor", false), second, "1.0", "1.0", null, "live");
                // This edit must survive every individual and bulk update; repeating an install of
                // the same version could otherwise yield a byte-identical marker and payload.
                string pinnedNote = Path.Combine(second, "Editor", "1.0", "user-note");
                File.WriteAllText(pinnedNote, "keep");

                window.Close();
                window = NewWindow();
                window.Show();
                await Ready();
                // Leave Catalog focused on the sample and Release. The installed row, not
                // the catalog selection or selected library item, determines the source/channel.
                Pages().SelectedIndex = 1;
                var pinned = Row("Editor", false);
                Library().SelectedItem = pinned;
                Check(!RowButton(pinned, "Update").IsEffectivelyVisible, "Pinned row offered Update");
                Publish("2.0", "1.0"); // No Settings reload: Update must consult the changed catalog.
                await ClickAsync(RowButton(Row("Editor", true), "Update"));
                var updated = Row("Editor", true);
                string currentMarker = CheckInstall(updated, second, "latest-beta", "2.0", ReleaseChannel.Beta, "live");
                Check(!Directory.Exists(Path.Combine(second, "Editor", "2.0")), "Individual update created a pinned folder");
                int count = downloads.Count;
                string currentNote = Path.Combine(second, "Editor", "latest-beta", "user-note");
                File.WriteAllText(currentNote, "keep");
                await ClickAsync(RowButton(updated, "Update"));
                Check(Status().Contains("current", StringComparison.OrdinalIgnoreCase) && downloads.Count == count && File.Exists(currentNote) &&
                    CheckInstall(Row("Editor", true), second, "latest-beta", "2.0", ReleaseChannel.Beta, "live") == currentMarker,
                    "An already-current update downloaded or replaced the installed copy");

                Publish("3.0", "2.0");
                File.Delete(dead);
                await SelectRoot(first);
                Pages().SelectedIndex = 0; // The bulk action is global, not an Installed-only action.
                await ClickAsync(Get<Button>("UpdateAllApps"));
                Check(Status().Contains("Updated: 2") && Status().Contains("Editor") && Status().Contains("dead.json"),
                    "Bulk results did not identify both the successful updates and the unrefreshable source");
                Check(CheckInstall(Row("Editor", true), first, "latest-beta", "1.0", ReleaseChannel.Beta, "dead") == deadMarker,
                    "An unavailable source's installation was replaced");
                CheckInstall(Row("Companion", true), first, "latest", "2.0", ReleaseChannel.Release, "live");
                await SelectRoot(second);
                CheckInstall(Row("Editor", true), second, "latest-beta", "3.0", ReleaseChannel.Beta, "live");
                Check(CheckInstall(Row("Editor", false), second, "1.0", "1.0", null, "live") == pinnedMarker &&
                    File.Exists(pinnedNote) && downloads.Count == count + 2 &&
                    Directory.GetDirectories(Path.Combine(second, "Editor")).Select(Path.GetFileName)
                        .Order(StringComparer.Ordinal).SequenceEqual(["1.0", "latest-beta"]),
                    "Bulk update touched the pin, fetched extra packages or left extra version folders");

                // Start with a newer offered version and the other Editor feed genuinely unavailable.
                Publish("4.0", "2.0");
                window.Close();
                window = NewWindow();
                window.Width = window.MinWidth;
                window.Show();
                await Ready();
                catalogRemove = Get<Button>("CatalogUninstall");
                SelectCatalog(live, "Editor", ReleaseChannel.Release);
                Check(!catalogRemove.IsVisible, "Release offered to uninstall the tracked Beta");
                SelectCatalog(live, "Editor", ReleaseChannel.Beta);
                Get<ComboBox>("Versions").SelectedIndex = 1; // 4.0 is offered but is not installed.
                Check(!catalogRemove.IsVisible, "Uninstalled numbered release offered Uninstall");
                Get<ComboBox>("Versions").SelectedIndex = 0;
                Library().SelectedItem = Row("Editor", false);
                await Remove(catalogRemove, Row("Editor", true), confirm: true);
                Check(!catalogRemove.IsVisible && Get<Button>("Install").IsEnabled && File.Exists(pinnedNote) &&
                    !Directory.Exists(Path.Combine(second, "Editor", "latest-beta")), "Catalog did not remove only the tracked Beta");
                await SelectRoot(first);
                Check(!catalogRemove.IsVisible, "Same app ID in a different feed claimed the offline Editor");
                Pages().SelectedIndex = 1;
                var companion = Row("Companion", true);
                Library().SelectedItem = companion;
                await Remove(RowButton(Row("Editor", true), "Uninstall"), Row("Editor", true), confirm: true);
                Check(Library().Items.Cast<InstalledApp>().Single() == companion && File.Exists(companion.LaunchFile) &&
                    !Directory.Exists(Path.Combine(first, "Editor", "latest-beta")) && File.Exists(pinnedNote) && downloads.Count == count + 2,
                    "Offline uninstall removed a sibling or fetched a package");
                return true;
            }
            finally { window.Close(); temp.Delete(true); }
        }, timeout.Token).GetAwaiter().GetResult();
    });

    private static void WriteCatalog(string path, params (string Name, string Version, string Channel)[] entries)
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "macos";
        string file = $"{os}X-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}.zip";
        string source = Path.GetFileNameWithoutExtension(path);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            apps = entries.GroupBy(e => e.Name).Select(app => new
            {
                id = app.Key, name = app.Key, publisher = source, category = "Examples", description = "",
                repository = "https://fixtures.invalid/repo",
                versions = app.Select(e => new { version = e.Version, channel = e.Channel,
                    packages = new[] { $"https://packages.invalid/{source}/{e.Name}/{e.Version}/{file}" } })
            })
        }));
    }

    private sealed class Packages(ConcurrentQueue<string> downloads) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { Host: "packages.invalid" } uri)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            string label = string.Join('/', uri.AbsolutePath.Trim('/').Split('/').SkipLast(1));
            downloads.Enqueue(label);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(HubFixture.PortableZip(label)) });
        }
    }
}
