using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleAppHub;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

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
            new HubSettings("", [root], root).Save(settings);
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
            try
            {
                window.Show();
                await Ready();
                var search = Control<TextBox>("Search");
                Check(Control<ListBox>("Apps").SelectedItem is AppInfo { Name: "Welcome Guide" }, "Bundled catalog not selected");
                search.Text = "does-not-match";
                Dispatcher.UIThread.RunJobs();
                Check(Control<ListBox>("Apps").ItemCount == 0, "Empty search result expected");
                search.Text = "welcome";
                Dispatcher.UIThread.RunJobs();
                Control<ComboBox>("Channels").SelectedItem = ReleaseChannel.Testing;
                Check(!Control<Button>("Install").IsEnabled, "Empty release channel allowed installation");
                Control<ComboBox>("Channels").SelectedItem = ReleaseChannel.Release;
                var packages = Control<ComboBox>("Packages");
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
                return true;
            }
            finally
            {
                window.Close();
                Directory.Delete(temp, recursive: true);
            }
        }, timeout.Token).GetAwaiter().GetResult();
    }
}
