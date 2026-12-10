using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SimpleAppHub;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;
using SimpleAppHub.Tests;

internal static class DesktopSmoke
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    // Dispose must run outside the session's dispatcher: Dispose waits for that thread to exit.
    public static Task RunAsync() => Task.Run(RunSession);

    private static void RunSession()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopSmoke));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        session.Dispatch(async () =>
        {
            string temp = Directory.CreateTempSubdirectory("SimpleAppHub-UI-").FullName;
            string settings = Path.Combine(temp, "settings.json");
            string root = Path.Combine(temp, "apps");
            string first = WriteCatalog(temp, "first");
            string second = WriteCatalog(temp, "second");
            // A real settings file from the single-catalog version.
            File.WriteAllText(settings, JsonSerializer.Serialize(new { Catalog = first, Roots = new[] { root }, ActiveRoot = root }));
            int requests = 0;
            bool cacheable = false;
            bool conditionalReload = false;
            var response = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
#if !BUILT_IN_UPDATES
            int releaseRequests = 0;
            var releaseTag = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
#endif
            async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
            {
#if !BUILT_IN_UPDATES
                if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri ==
                    "https://api.github.com/repos/zezba9000/SimpleAppHub/releases/latest" && request.Headers.UserAgent.Count > 0)
                {
                    if (++releaseRequests > 1) return new(HttpStatusCode.ServiceUnavailable);
                    var tag = await releaseTag.Task.WaitAsync(token);
                    return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                        { tag_name = tag, draft = false, prerelease = false })) };
                }
#endif
                if (request.RequestUri != HubSettings.DefaultCatalog)
                    throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
                Interlocked.Increment(ref requests);
                var status = await response.Task.WaitAsync(token);
                var result = new HttpResponseMessage(status);
                if (status == HttpStatusCode.NotModified)
                    conditionalReload = request.Headers.IfNoneMatch.Any(t => t.Tag == "\"catalog-1\"") && request.Headers.CacheControl?.NoCache == true;
                else result.Content = new StringContent(File.ReadAllText(second));
                result.Headers.CacheControl = cacheable ? new CacheControlHeaderValue { MaxAge = TimeSpan.FromHours(1) }
                    : new CacheControlHeaderValue { NoStore = true };
                result.Headers.ETag = new EntityTagHeaderValue("\"catalog-1\"");
                return result;
            }
            MainWindow NewWindow() => new(settings, new RemoteHandler(Respond));
            var window = NewWindow();
            T Control<T>(string name) where T : Control => window.FindControl<T>(name) ?? throw new Exception($"Missing {name}.");
            void SelectPinned()
            {
                var versions = Control<ComboBox>("Versions");
                versions.SelectedItem = versions.Items.Cast<AppVersion>().Single(v => v.Version == "1.0");
            }
            void Click(string name)
            {
                var button = Control<Button>(name);
                if (!button.IsEffectivelyEnabled) throw new Exception($"{name} is disabled: {Control<TextBlock>("Status").Text}");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            async Task Ready()
            {
                while (!Control<TabControl>("Pages").IsEnabled)
                    await Task.Delay(10, timeout.Token);
            }
            void Answer(string label)
            {
                var dialog = window.OwnedWindows.Single();
                var button = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            void Check(bool success, string message)
            {
                if (!success) throw new Exception($"{message} ({Control<TextBlock>("Status").Text})");
            }
            async Task AddCatalog(string address)
            {
                Control<TextBox>("CatalogAddress").Text = address;
                Dispatcher.UIThread.RunJobs();
                Click("AddCatalog");
                await Ready();
            }
            async Task ChangeAddress(string address)
            {
                Control<TextBox>("CatalogAddress").Text = address;
                Dispatcher.UIThread.RunJobs();
                Click("EditCatalog");
                await Ready();
            }
            try
            {
#if BUILT_IN_UPDATES
                int checks = 0, installs = 0;
                window.AttachHubUpdates(_ =>
                {
                    checks++;
                    return Task.FromResult<SimpleUpdate.Integrations.UpdateButton.Offer?>(new("99.0.0", _ =>
                    {
                        installs++;
                        throw new IOException("fixture: failed to stage update");
                    }));
                });
#endif
                window.Show();
                await Ready();
                var search = Control<TextBox>("Search");
                Check(window.Icon != null, "Missing app icon");
                var version = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
                Check(window.Title == $"SimpleAppHub v{version}", "Window title does not show the running version");
                var hubUpdates = Control<Button>("HubUpdates");
#if BUILT_IN_UPDATES
                using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "simpleupdate.json")));
                Check(config.RootElement.GetProperty("version").GetString() == version, "Update config differs from running version");
                Check(checks == 1 && installs == 0 && hubUpdates.IsEffectivelyVisible && Equals(hubUpdates.Content, "Update available…")
                    && window.OwnedWindows.Count == 0, "Startup update check should only advertise a new release");
                Click("HubUpdates");
                Check(!Control<TabControl>("Pages").IsEffectivelyEnabled && installs == 0, "Catalog actions and hub update overlap");
                Answer("Not now");
                while (!hubUpdates.IsEnabled) await Task.Delay(10, timeout.Token);
                Check(installs == 0, "Dismissing an offer installed an update");
                Click("HubUpdates");
                Answer("Install and restart");
                while (window.OwnedWindows.All(w => w.Title != "Could not install update")) await Task.Delay(10, timeout.Token);
                Answer("OK");
                while (!hubUpdates.IsEnabled) await Task.Delay(10, timeout.Token);
                Check(installs == 1 && Control<TabControl>("Pages").IsEffectivelyEnabled, "Failed update did not return control to the hub");
#else
                Check(!hubUpdates.IsEffectivelyVisible && !typeof(MainWindow).Assembly.GetReferencedAssemblies().Any(a => a.Name == "SimpleUpdate"),
                    "Store build exposed hub updates or retained the updater assembly reference");
                var notice = Control<TextBlock>("HubReleaseNotice");
                Check(releaseRequests == 1 && !notice.IsVisible && Control<TabControl>("Pages").IsEffectivelyEnabled,
                    "Pending release check should not interrupt browsing or show a notice");
                string newer = $"v{HubRelease.Current.Major}.{HubRelease.Current.Minor}.{HubRelease.Current.Build + 1}";
                releaseTag.SetResult(newer);
                while (!notice.IsVisible) await Task.Delay(10, timeout.Token);
                Check(notice.IsEffectivelyVisible && notice.Text!.Contains(newer) && notice.Text.Contains("store") &&
                    !hubUpdates.IsVisible && window.OwnedWindows.Count == 0, "New release should only show a store update notice");
#endif
                // Disabling a bundled source leaves the JSON catalogs alone; that preference survives restart.
                Control<TabControl>("Pages").SelectedIndex = 3;
                var plugins = Control<ListBox>("PluginList");
                var blender = plugins.SelectedItem;
                plugins.SelectedItem = plugins.Items.Single(p => p!.ToString() == "Krita (built-in, enabled)");
                Check(Control<ListBox>("Apps").Items.Cast<CatalogApp>().Any(e => e.Feed.Key == "plugin:krita") &&
                    !Control<Button>("RemovePlugin").IsVisible && Control<StackPanel>("PluginSettingsPage").IsEffectivelyVisible,
                    "Krita should be an enabled, non-removable built-in with a settings page on upgrade");
                Click("ToggleBuiltIn");
                Check(!HubSettings.Load(settings).KritaEnabled && Control<ListBox>("Apps").Items.Cast<CatalogApp>().All(e => e.Feed.Key != "plugin:krita"),
                    "Disabling Krita did not hide only its catalog");
                plugins.SelectedItem = blender;
                Check(Control<ListBox>("Apps").Items.Cast<CatalogApp>().Any(e => e.Feed.Key == "plugin:blender")
                    && Control<StackPanel>("PluginSettingsPage").IsEffectivelyVisible && !Control<Button>("SavePluginSettings").IsVisible,
                    "Bundled Blender source or its empty settings page is missing");
                Check(!Control<Button>("RemovePlugin").IsVisible && Equals(Control<Button>("ToggleBuiltIn").Content, "Disable plugin"),
                    "A bundled plugin should only offer Disable");
                Control<Button>("RemovePlugin").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!window.OwnedWindows.Any() && HubSettings.Load(settings).BlenderEnabled, "Bundled removal handler was not guarded");
                Click("ToggleBuiltIn");
                await Ready();
                Check(Equals(Control<Button>("ToggleBuiltIn").Content, "Enable plugin") && !HubSettings.Load(settings).BlenderEnabled &&
                    Control<ListBox>("Apps").Items.Cast<CatalogApp>().All(e => e.Feed.Key != "plugin:blender"),
                    "Disabling Blender did not hide its catalog and offer Enable");
                Control<TabControl>("Pages").SelectedIndex = 0;
                var catalogs = Control<ListBox>("CatalogList");
                Check(catalogs.ItemCount == 3 && !Control<Button>("RemoveCatalog").IsEnabled, "Sample or migrated catalogs missing");
                Control<Button>("RemoveCatalog").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(catalogs.ItemCount == 3, "Built-in catalog removal was not guarded");
                Check(Control<ListBox>("Apps").SelectedItem is CatalogApp { App.Name: "Welcome Guide" }, "Bundled catalog not selected");
                Control<TabControl>("Pages").SelectedIndex = 2;
                var remote = catalogs.Items.Cast<CatalogFeed>().Single(f => f.Address == HubSettings.DefaultCatalog);
                catalogs.SelectedItem = remote;
                Check(!Control<Button>("RestoreDefaultCatalog").IsVisible, "Restore shown for an existing default");
                Check(requests == 1 && remote.IsLoading && remote.Label.Contains("default") &&
                    Control<TextBox>("CatalogAddress").Text == HubSettings.DefaultCatalog.AbsoluteUri &&
                    Control<Button>("RemoveCatalog").IsEffectivelyEnabled && Control<ListBox>("Apps").ItemCount == 2,
                    "A stalled default fetch blocked Settings or local catalogs");
                response.SetResult(HttpStatusCode.ServiceUnavailable);
                while (remote.IsLoading) await Task.Delay(10, timeout.Token);
                Check(Control<TextBlock>("CatalogStatus").Text?.Contains(remote.Label) == true &&
                    remote.LoadError != null && Control<ListBox>("Apps").ItemCount == 2, "Remote failure hid healthy catalogs or lacked an explanation");

                await ChangeAddress(Path.Combine(temp, "missing-replacement.json"));
                Check(HubSettings.Load(settings).Catalogs.Contains(remote.Address.AbsoluteUri), "Failed edit removed the default");
                await ChangeAddress(second);
                Check(Control<Button>("RestoreDefaultCatalog").IsVisible, "Editing the default address did not offer restore");
                Check(HubSettings.Load(settings).Catalogs.SequenceEqual([new Uri(first).AbsoluteUri, new Uri(second).AbsoluteUri]),
                    "Default address edit did not preserve the feed list");
                response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                response.SetResult(HttpStatusCode.OK);
                await ChangeAddress(remote.Address.AbsoluteUri);
                remote = (CatalogFeed)catalogs.SelectedItem!;
                Check(remote.Address == HubSettings.DefaultCatalog && remote.Apps.Single().Feed.Label.Contains("default"),
                    "Working remote was not restored or identifiable in results");
                response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Click("ReloadCatalog");
                Click("RemoveCatalog");
                response.SetResult(HttpStatusCode.OK);
                while (remote.IsLoading) await Task.Delay(10, timeout.Token);
                Check(catalogs.ItemCount == 2 && Control<ListBox>("Apps").ItemCount == 2 && !Control<TextBlock>("CatalogStatus").IsVisible,
                    "A late response restored the removed default");
                Control<TabControl>("Pages").SelectedIndex = 0;
                search.Text = "does-not-match";
                Dispatcher.UIThread.RunJobs();
                Check(Control<ListBox>("Apps").ItemCount == 0, "Empty search result expected");
                search.Text = "welcome";
                Dispatcher.UIThread.RunJobs();
                Control<ComboBox>("Channels").SelectedItem = ReleaseChannel.Testing;
                Check(!Control<Button>("Install").IsEnabled, "Empty release channel allowed installation");
                Control<ComboBox>("Channels").SelectedItem = ReleaseChannel.Release;
                SelectPinned();
                var packages = Control<ComboBox>("Packages");
                string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "macos";
                Check(packages.ItemCount == 2 && packages.Items.Cast<AppPackage>().All(p => p.FileName.StartsWith(os)), "Foreign OS shown in package picker");
                packages.SelectedItem = packages.Items.Cast<AppPackage>().First(p => p.PlatformWarning != null);
                Click("Install");
                Check(!hubUpdates.IsEffectivelyEnabled, "Hub update must not interrupt a package install");
                Answer("Cancel");
                await Ready();
                Check(Control<ListBox>("Library").ItemCount == 0, "Cancel installed a package");
                Click("Install");
                Answer("Continue");
                await Ready();
                Check(Control<ListBox>("Library").ItemCount == 1, "Expected one installed sample");
                window.Close();

                window = NewWindow();
                window.Show();
                await Ready();
#if !BUILT_IN_UPDATES
                Check(releaseRequests == 2 && !Control<TextBlock>("HubReleaseNotice").IsVisible, "Offline store check showed a stale alert");
#endif
                Check(requests == 3 && Control<ListBox>("CatalogList").ItemCount == 2, "Removed default was fetched or listed after restart");
                SelectPinned();
                Check(Control<Button>("Repair").IsEnabled, "Version not rediscovered after restart");
                Click("Repair");
                if (window.OwnedWindows.Count > 0) Answer("Continue");
                await Ready();
                Control<TabControl>("Pages").SelectedIndex = 1;
                Click("Uninstall");
                Answer("Uninstall");
                await Ready();
                Check(Control<ListBox>("Library").ItemCount == 0 && !Directory.Exists(Path.Combine(root, "Welcome Guide", "1.0")),
                    "Uninstall did not remove the selected version");
                Control<TabControl>("Pages").SelectedIndex = 2;
                string alternate = Path.Combine(temp, "alternate");
                Control<TextBox>("NewRoot").Text = alternate;
                Click("AddRoot");
                await Ready();
                Check(HubSettings.Load(settings).ActiveRoot == alternate, "New location was not saved");
                Click("RemoveRoot");
                await Ready();
                Check(HubSettings.Load(settings).ActiveRoot == root, "Remaining location was not selected");

                await AddCatalog(second);
                await AddCatalog(new Uri(second).AbsoluteUri);
                await AddCatalog(HubSettings.SampleCatalog.LocalPath);
                await AddCatalog(Path.Combine(temp, "missing.json"));
                catalogs = Control<ListBox>("CatalogList");
                Check(catalogs.ItemCount == 3 && HubSettings.Load(settings).Catalogs.Length == 2, "Catalog add, duplication or rollback failed");
                var apps = Control<ListBox>("Apps");
                Check(apps.ItemCount == 3, "Results from all catalogs were not combined");
                Control<TabControl>("Pages").SelectedIndex = 0;
                apps.SelectedItem = apps.Items.Cast<CatalogApp>().Single(e => e.Feed.Address.LocalPath == second);
                SelectPinned();
                var mapped = (AppPackage)Control<ComboBox>("Packages").SelectedItem!;
                Check(mapped.FileName == "SharedApp-portable.zip" && mapped.TargetLabel != null && mapped.DisplayName.Contains("x64"),
                    "Package picker lost the mapped target or the upstream filename");
                Click("Install");
                if (window.OwnedWindows.Count > 0) Answer("Continue");
                await Ready();
                var installed = Control<ListBox>("Library").Items.Cast<InstalledApp>().Single();
                Check(File.ReadAllText(installed.LaunchFile) == "second", "Package came from the wrong catalog");
                apps.SelectedItem = apps.Items.Cast<CatalogApp>().Single(e => e.Feed.Address.LocalPath == first);
                SelectPinned();
                Check(!Control<Button>("Install").IsEnabled && !Control<Button>("Repair").IsEnabled, "Duplicate app ID claimed another catalog's install");

                File.Move(second, second + ".bak");
                window.Close();
                window = NewWindow();
                window.Show();
                await Ready();
                catalogs = Control<ListBox>("CatalogList");
                apps = Control<ListBox>("Apps");
                Check(catalogs.ItemCount == 3 && apps.ItemCount == 2 && Control<ListBox>("Library").ItemCount == 1, "Unavailable catalog hid healthy sources or installs");
                Control<TabControl>("Pages").SelectedIndex = 2;
                catalogs.SelectedItem = catalogs.Items.Cast<CatalogFeed>().Single(f => f.Address.LocalPath == second);
                File.Move(second + ".bak", second);
                Click("ReloadCatalog");
                while (((CatalogFeed)catalogs.SelectedItem!).IsLoading) await Task.Delay(10, timeout.Token);
                Check(apps.ItemCount == 3, "Reload did not restore the catalog");
                apps.SelectedItem = apps.Items.Cast<CatalogApp>().Single(e => e.Feed.Address.LocalPath == second);
                SelectPinned();
                Check(Control<Button>("Repair").IsEnabled, "Installed version lost its original catalog after restart");
                Click("RemoveCatalog");
                await Ready();
                Check(catalogs.ItemCount == 2 && apps.ItemCount == 2 && HubSettings.Load(settings).Catalogs.Length == 1, "Removed catalog not removed from settings and results");
                Check(File.Exists(installed.LaunchFile) && Control<ListBox>("Library").ItemCount == 1, "Removing a catalog removed an installed app");

                var restore = Control<Button>("RestoreDefaultCatalog");
                Check(restore.IsEffectivelyVisible, "Removed default cannot be restored in Settings");
                response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Click("RestoreDefaultCatalog");
                remote = (CatalogFeed)catalogs.SelectedItem!;
                Check(!restore.IsVisible && remote.Address == HubSettings.DefaultCatalog && remote.IsLoading &&
                    Control<TabControl>("Pages").IsEnabled, "Restore did not immediately configure and select the default");
                restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(requests == 4 && HubSettings.Load(settings).Catalogs.SequenceEqual([new Uri(first).AbsoluteUri, remote.Address.AbsoluteUri]),
                    "Restore duplicated a request, changed other feeds, or was not saved");
                response.SetResult(HttpStatusCode.ServiceUnavailable);
                while (remote.IsLoading) await Task.Delay(10, timeout.Token);
                Check(remote.LoadError != null && !restore.IsVisible && catalogs.ItemCount == 3, "Offline restore lost the configured default");
                window.Close();
                cacheable = true;
                response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                response.SetResult(HttpStatusCode.OK);
                window = NewWindow();
                window.Show();
                await Ready();
                remote = Control<ListBox>("CatalogList").Items.Cast<CatalogFeed>().Single(f => f.Address == HubSettings.DefaultCatalog);
                while (remote.IsLoading) await Task.Delay(10, timeout.Token);
                Check(!Control<Button>("RestoreDefaultCatalog").IsVisible && remote.Apps.Count == 1 && requests == 5,
                    "Restored default did not reload after restart");
                window.Close();
                window = NewWindow();
                window.Show();
                await Ready();
                Control<TabControl>("Pages").SelectedIndex = 2;
                catalogs = Control<ListBox>("CatalogList");
                remote = catalogs.Items.Cast<CatalogFeed>().Single(f => f.Address == HubSettings.DefaultCatalog);
                while (remote.IsLoading) await Task.Delay(10, timeout.Token);
                Check(remote.Apps.Count == 1 && requests == 5, "Fresh disk cache was not reused after restart");
                catalogs.SelectedItem = remote;
                response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                response.SetResult(HttpStatusCode.NotModified);
                Click("ReloadCatalog");
                while (remote.IsLoading) await Task.Delay(10, timeout.Token);
                Check(conditionalReload && requests == 6 && remote.LoadError == null && remote.Apps.Count == 1,
                    "Reload selected did not revalidate the cached catalog");
                response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                response.SetResult(HttpStatusCode.ServiceUnavailable);
                Click("ReloadCatalog");
                while (remote.IsLoading) await Task.Delay(10, timeout.Token);
                Check(remote.Apps.Count == 1 && Control<TextBlock>("CatalogStatus").Text?.Contains("cache", StringComparison.OrdinalIgnoreCase) == true,
                    "The app did not identify the cached results when the server was unavailable");
                Control<TabControl>("Pages").SelectedIndex = 3;
                Check(Equals(Control<Button>("ToggleBuiltIn").Content, "Enable plugin") && !Control<Button>("RemovePlugin").IsVisible,
                    "Disabled Blender did not stay listed and disabled after restart");
                Click("ToggleBuiltIn");
                await Ready();
                Check(Control<ListBox>("Apps").Items.Cast<CatalogApp>().Any(e => e.Feed.Key == "plugin:blender")
                    && HubSettings.Load(settings).BlenderEnabled, "Enabling Blender did not restore its catalog");
                plugins = Control<ListBox>("PluginList");
                plugins.SelectedItem = plugins.Items.Single(p => p!.ToString() == "Krita (built-in, disabled)");
                Click("ToggleBuiltIn");
                Check(Control<ListBox>("Apps").Items.Cast<CatalogApp>().Any(e => e.Feed.Key == "plugin:krita") &&
                    HubSettings.Load(settings).KritaEnabled, "Re-enabling Krita did not restore its catalog");
                return true;
            }
            finally
            {
                window.Close();
                Directory.Delete(temp, recursive: true);
            }
        }, timeout.Token).GetAwaiter().GetResult();
    }

    private sealed class RemoteHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private static string WriteCatalog(string temp, string label)
    {
        string directory = Directory.CreateDirectory(Path.Combine(temp, label)).FullName;
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "macos";
        object release;
        if (label == "second")
        {
            const string asset = "SharedApp-portable.zip", launch = "app/readme.txt";
            File.WriteAllBytes(Path.Combine(directory, asset), HubFixture.Zip((launch, label)));
            release = new { version = "1.0", channel = "Release", packages = Array.Empty<string>(),
                packageTargets = new Dictionary<string, object> { [os] = new { x64 = new { url = asset, launch } } } };
        }
        else
        {
            string asset = $"{os}X-x64.zip";
            File.WriteAllBytes(Path.Combine(directory, asset), HubFixture.PortableZip(label));
            release = new { version = "1.0", channel = "Release", packages = new[] { asset } };
        }
        string path = Path.Combine(directory, "catalog.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            apps = new[] { new { id = "shared.id", name = "Shared App", publisher = label, category = "Examples",
                description = "", repository = "https://github.com/example/app",
                versions = new[] { release } } }
        }));
        return path;
    }
}
