using System.Diagnostics;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Services;

namespace SimpleAppHub;

public partial class MainWindow : Window
{
    private readonly HttpClient _client = new();
    private readonly IAppInstaller _installer = new AppInstaller();
    private readonly string _settingsFile;
    private HubSettings _settings = HubSettings.Defaults();
    private IAppSourcePlugin? _source;
    private IReadOnlyList<AppInfo> _catalog = [];
    private IReadOnlyList<AppVersion> _versions = [];
    private IReadOnlyList<InstalledApp> _installed = [];
    private bool _changingLocations;

    public MainWindow() : this(HubSettings.DefaultFile) { }

    internal MainWindow(string settingsFile)
    {
        _settingsFile = settingsFile;
        InitializeComponent();
        Channels.ItemsSource = Enum.GetValues<ReleaseChannel>();
        Channels.SelectedItem = ReleaseChannel.Release;
        Search.TextChanged += (_, _) => FilterApps();
        Categories.SelectionChanged += (_, _) => FilterApps();
        Apps.SelectionChanged += async (_, _) => await LoadVersionsAsync();
        Channels.SelectionChanged += (_, _) => FilterVersions();
        Versions.SelectionChanged += (_, _) => SelectPackages();
        Packages.SelectionChanged += (_, _) => RefreshActions();
        Library.SelectionChanged += (_, _) => RefreshActions();
        Install.Click += async (_, _) => await ManageAsync(Operation.Install);
        Repair.Click += async (_, _) => await ManageAsync(Operation.Repair);
        Update.Click += async (_, _) => await ManageAsync(Operation.Update);
        Uninstall.Click += async (_, _) => await RunAsync(UninstallAsync);
        Launch.Click += async (_, _) => await RunAsync(LaunchAsync);
        LoadCatalog.Click += async (_, _) => await RunAsync(() => LoadCatalogAsync(CatalogAddress.Text?.Trim() ?? "", save: true));
        AddRoot.Click += async (_, _) => await RunAsync(AddRootAsync);
        RemoveRoot.Click += async (_, _) => await RunAsync(RemoveRootAsync);
        Location.SelectionChanged += async (_, _) =>
        {
            if (!_changingLocations && Location.SelectedItem is string root && root != _settings.ActiveRoot)
                await RunAsync(() => ChangeLocationsAsync(_settings with { ActiveRoot = root }));
        };
        Opened += async (_, _) => await InitializeAsync();
        Closed += (_, _) => _client.Dispose();
        RefreshActions();
    }

    private async Task InitializeAsync()
    {
        string? settingsError = null;
        try { _settings = HubSettings.Load(_settingsFile); }
        catch (Exception ex) { settingsError = $"Using default settings: {ex.Message}"; }
        ShowLocations();
        CatalogAddress.Text = _settings.Catalog;
        await RunAsync(RefreshInstalledAsync);
        string? libraryError = Status.Text;
        await RunAsync(() => LoadCatalogAsync(_settings.Catalog, save: false));
        Status.Text = string.Join("  ", new[] { settingsError, libraryError, Status.Text }.Where(s => !string.IsNullOrEmpty(s)));
    }

    private async Task RunAsync(Func<Task> action)
    {
        Pages.IsEnabled = Location.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            Pages.IsEnabled = Location.IsEnabled = true;
            RefreshActions();
        }
    }

    private async Task LoadCatalogAsync(string address, bool save)
    {
        Status.Text = "Loading catalog…";
        HubSettings settings = _settings with { Catalog = address };
        IAppSourcePlugin source = new CodeReposSource(_client, settings.CatalogUri());
        var catalog = await source.GetCatalogAsync();
        if (save) settings.Save(_settingsFile);
        _source = source;
        _catalog = catalog;
        _settings = settings;
        Search.Text = "";
        Categories.ItemsSource = new[] { "All categories" }.Concat(catalog.Select(a => a.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)).ToArray();
        Categories.SelectedIndex = 0;
        FilterApps();
        Status.Text = address.Length == 0 ? "Bundled catalog loaded." : $"Catalog loaded from {address}.";
        if (save) Pages.SelectedIndex = 0;
    }

    private void FilterApps()
    {
        string query = Search.Text?.Trim() ?? "";
        string? category = Categories.SelectedIndex > 0 ? Categories.SelectedItem as string : null;
        AppInfo[] matches = _catalog.Where(a =>
            (category is null || string.Equals(a.Category, category, StringComparison.OrdinalIgnoreCase)) &&
            (a.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || a.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase)
             || a.Description.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        AppInfo? previous = Apps.SelectedItem as AppInfo;
        Apps.ItemsSource = matches;
        Apps.SelectedItem = matches.FirstOrDefault(a => a.Id == previous?.Id) ?? matches.FirstOrDefault();
        ResultCount.Text = matches.Length switch { 0 => "No matching apps", 1 => "1 app", _ => $"{matches.Length} apps" };
    }

    private async Task LoadVersionsAsync()
    {
        _versions = [];
        FilterVersions();
        if (Apps.SelectedItem is not AppInfo app || _source is not { } source) return;
        try
        {
            var versions = await source.GetVersionsAsync(app);
            if (!ReferenceEquals(Apps.SelectedItem, app) || _source != source) return;
            _versions = versions;
            FilterVersions();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(Apps.SelectedItem, app) && _source == source) Status.Text = ex.Message;
        }
    }

    private void FilterVersions()
    {
        var available = _versions.Where(v => Equals(v.Channel, Channels.SelectedItem) && v.Packages.Count > 0).ToArray();
        Versions.ItemsSource = available;
        Versions.SelectedItem = available.FirstOrDefault();
        SelectPackages();
    }

    private void SelectPackages()
    {
        var packages = (Versions.SelectedItem as AppVersion)?.Packages;
        Packages.ItemsSource = packages;
        Packages.SelectedItem = packages?.FirstOrDefault(p => p.PlatformWarning is null) ?? packages?.FirstOrDefault();
        RefreshActions();
    }

    private void RefreshActions()
    {
        var app = Apps.SelectedItem as AppInfo;
        var version = Versions.SelectedItem as AppVersion;
        var package = Packages.SelectedItem as AppPackage;
        var installed = _installed.Where(i => i.AppId == app?.Id).ToArray();
        bool exists = installed.Any(i => i.Version == version?.Version);
        Install.IsEnabled = package != null && !exists;
        Repair.IsEnabled = package != null && exists;
        var latest = Versions.ItemsSource?.Cast<AppVersion>().FirstOrDefault();
        Update.IsEnabled = latest != null && installed.Length > 0 && !installed.Any(i => i.Version == latest.Version);
        Launch.IsEnabled = Uninstall.IsEnabled = Library.SelectedItem is InstalledApp;
        RemoveRoot.IsEnabled = _settings.Roots.Length > 1;
        PackageNote.Text = package?.PlatformWarning ?? (package == null ? "No package in this channel."
            : exists ? "This version is installed at the selected location." : "Ready to install at the selected location.");
    }

    private enum Operation { Install, Repair, Update }

    private Task ManageAsync(Operation operation) => RunAsync(async () =>
    {
        if (Apps.SelectedItem is not AppInfo app || _source is null) return;
        if (operation == Operation.Update) Versions.SelectedIndex = 0;
        if (Versions.SelectedItem is not AppVersion version || Packages.SelectedItem is not AppPackage package) return;
        if (package.PlatformWarning is { } warning && !await ConfirmAsync("Package compatibility", warning, "Continue")) return;
        var request = new InstallRequest(app, version, package, _settings.ActiveRoot);
        Status.Text = $"Working on {app.Name} {version.Version}…";
        try
        {
            switch (operation)
            {
                case Operation.Install: await _installer.InstallAsync(request, _source); break;
                case Operation.Update: await _installer.UpdateAsync(request, _source); break;
                case Operation.Repair: await _installer.RepairAsync(request, _source); break;
            }
        }
        finally { await RefreshInstalledAsync(); }
        Status.Text = $"{app.Name} {version.Version} is installed.";
    });

    private async Task RefreshInstalledAsync()
    {
        var previous = Library.SelectedItem as InstalledApp;
        _installed = [];
        Library.ItemsSource = _installed;
        InstalledCount.Text = "No installations loaded.";
        _installed = await Task.Run(() => _installer.ListInstalled(_settings.ActiveRoot));
        Library.ItemsSource = _installed;
        Library.SelectedItem = _installed.FirstOrDefault(a => a.AppId == previous?.AppId && a.Version == previous.Version) ?? _installed.FirstOrDefault();
        InstalledCount.Text = _installed.Count switch
        {
            0 => "No versions installed at this location", 1 => "1 installed version", _ => $"{_installed.Count} installed versions"
        };
        RefreshActions();
    }

    private async Task UninstallAsync()
    {
        if (Library.SelectedItem is not InstalledApp app ||
            !await ConfirmAsync("Uninstall version", $"Remove {app.Name} {app.Version} from {app.Root}?", "Uninstall")) return;
        try { await _installer.UninstallAsync(app); }
        finally { await RefreshInstalledAsync(); }
        Status.Text = $"Removed {app.Name} {app.Version}.";
    }

    private Task LaunchAsync()
    {
        if (Library.SelectedItem is InstalledApp app)
        {
            string directory = Path.Combine(app.Root, app.Name, app.Version);
            if (!File.Exists(app.LaunchFile)) throw new FileNotFoundException("Launch file missing. Repair this version from the Catalog tab.");
            Process.Start(new ProcessStartInfo(app.LaunchFile) { WorkingDirectory = directory, UseShellExecute = true })?.Dispose();
            Status.Text = $"Opened {app.Name} {app.Version}.";
        }
        return Task.CompletedTask;
    }

    private Task<bool> ConfirmAsync(string title, string message, string action)
    {
        var dialog = new Window { Title = title, Width = 430, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var proceed = new Button { Content = action };
        cancel.Click += (_, _) => dialog.Close(false);
        proceed.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 16,
            Children = { new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { cancel, proceed } } }
        };
        return dialog.ShowDialog<bool>(this);
    }

    private void ShowLocations()
    {
        _changingLocations = true;
        try
        {
            Location.ItemsSource = _settings.Roots;
            Location.SelectedItem = _settings.ActiveRoot;
        }
        finally { _changingLocations = false; }
    }

    private async Task ChangeLocationsAsync(HubSettings next)
    {
        try
        {
            next.Save(_settingsFile);
            _settings = next;
        }
        finally { ShowLocations(); }
        await RefreshInstalledAsync();
        Status.Text = $"Selected {next.ActiveRoot}.";
    }

    private async Task AddRootAsync()
    {
        string root = HubSettings.NormalizeRoot(NewRoot.Text?.Trim() ?? "");
        var roots = _settings.Roots.Append(root).Distinct(HubSettings.PathComparer).ToArray();
        await ChangeLocationsAsync(_settings with { Roots = roots, ActiveRoot = roots.First(r => HubSettings.PathComparer.Equals(r, root)) });
        NewRoot.Text = "";
    }

    private Task RemoveRootAsync()
    {
        var roots = _settings.Roots.Where(r => !HubSettings.PathComparer.Equals(r, _settings.ActiveRoot)).ToArray();
        return roots.Length == 0 ? Task.CompletedTask : ChangeLocationsAsync(_settings with { Roots = roots, ActiveRoot = roots[0] });
    }
}