using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
            var window = new MainWindow(settings);
            T Control<T>(string name) where T : Control => window.FindControl<T>(name) ?? throw new Exception($"Missing {name}.");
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
            try
            {
                window.Show();
                await Ready();
                var search = Control<TextBox>("Search");
                Check(window.Icon != null, "Missing app icon");
                var catalogs = Control<ListBox>("CatalogList");
                Check(catalogs.ItemCount == 2 && !Control<Button>("RemoveCatalog").IsEnabled, "Sample or migrated catalog missing");
                Control<Button>("RemoveCatalog").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(catalogs.ItemCount == 2, "Built-in catalog removal was not guarded");
                Check(Control<ListBox>("Apps").SelectedItem is CatalogApp { App.Name: "Welcome Guide" }, "Bundled catalog not selected");
                search.Text = "does-not-match";
                Dispatcher.UIThread.RunJobs();
                Check(Control<ListBox>("Apps").ItemCount == 0, "Empty search result expected");
                search.Text = "welcome";
                Dispatcher.UIThread.RunJobs();
                Control<ComboBox>("Channels").SelectedItem = ReleaseChannel.Testing;
                Check(!Control<Button>("Install").IsEnabled, "Empty release channel allowed installation");
                Control<ComboBox>("Channels").SelectedItem = ReleaseChannel.Release;
                var packages = Control<ComboBox>("Packages");
                string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "macos";
                Check(packages.ItemCount == 2 && packages.Items.Cast<AppPackage>().All(p => p.FileName.StartsWith(os)), "Foreign OS shown in package picker");
                packages.SelectedItem = packages.Items.Cast<AppPackage>().First(p => p.PlatformWarning != null);
                Click("Install");
                Answer("Cancel");
                await Ready();
                Check(Control<ListBox>("Library").ItemCount == 0, "Cancel installed a package");
                Click("Install");
                Answer("Continue");
                await Ready();
                Check(Control<ListBox>("Library").ItemCount == 1, "Expected one installed sample");
                window.Close();

                window = new MainWindow(settings);
                window.Show();
                await Ready();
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
                Click("Install");
                if (window.OwnedWindows.Count > 0) Answer("Continue");
                await Ready();
                var installed = Control<ListBox>("Library").Items.Cast<InstalledApp>().Single();
                Check(File.ReadAllText(installed.LaunchFile) == "second", "Package came from the wrong catalog");
                apps.SelectedItem = apps.Items.Cast<CatalogApp>().Single(e => e.Feed.Address.LocalPath == first);
                Check(!Control<Button>("Install").IsEnabled && !Control<Button>("Repair").IsEnabled, "Duplicate app ID claimed another catalog's install");

                File.Move(second, second + ".bak");
                window.Close();
                window = new MainWindow(settings);
                window.Show();
                await Ready();
                catalogs = Control<ListBox>("CatalogList");
                apps = Control<ListBox>("Apps");
                Check(catalogs.ItemCount == 3 && apps.ItemCount == 2 && Control<ListBox>("Library").ItemCount == 1, "Unavailable catalog hid healthy sources or installs");
                Control<TabControl>("Pages").SelectedIndex = 2;
                catalogs.SelectedItem = catalogs.Items.Cast<CatalogFeed>().Single(f => f.Address.LocalPath == second);
                File.Move(second + ".bak", second);
                Click("ReloadCatalog");
                await Ready();
                Check(apps.ItemCount == 3, "Reload did not restore the catalog");
                apps.SelectedItem = apps.Items.Cast<CatalogApp>().Single(e => e.Feed.Address.LocalPath == second);
                Check(Control<Button>("Repair").IsEnabled, "Installed version lost its original catalog after restart");
                Click("RemoveCatalog");
                await Ready();
                Check(catalogs.ItemCount == 2 && apps.ItemCount == 2 && HubSettings.Load(settings).Catalogs.Length == 1, "Removed catalog not removed from settings and results");
                Check(File.Exists(installed.LaunchFile) && Control<ListBox>("Library").ItemCount == 1, "Removing a catalog removed an installed app");
                return true;
            }
            finally
            {
                window.Close();
                Directory.Delete(temp, recursive: true);
            }
        }, timeout.Token).GetAwaiter().GetResult();
    }

    private static string WriteCatalog(string temp, string label)
    {
        string directory = Directory.CreateDirectory(Path.Combine(temp, label)).FullName;
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "macos";
        string asset = $"{os}X-x64.zip";
        File.WriteAllBytes(Path.Combine(directory, asset), HubFixture.PortableZip(label));
        string path = Path.Combine(directory, "catalog.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            apps = new[] { new { id = "shared.id", name = "Shared App", publisher = label, category = "Examples",
                description = "", repository = "https://github.com/example/app",
                versions = new[] { new { version = "1.0", channel = "Release", packages = new[] { asset } } } } }
        }));
        return path;
    }
}
