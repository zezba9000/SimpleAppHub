using System.Diagnostics;
using System.Net;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.CodeRepos;
using SimpleAppHub.Services;

namespace SimpleAppHub;

public partial class MainWindow : Window
{
    private readonly HttpClient _client;
    private readonly CookieContainer? _cookies;
    private readonly AppInstaller _installer;
    private readonly string _settingsFile;
    private readonly string _catalogCacheDirectory;
    private HubSettings _settings = HubSettings.Defaults();
    private readonly List<CatalogFeed> _feeds = [];
    private IEnumerable<CatalogFeed> AllFeeds => _feeds.Concat(_pluginFeeds.Values);
    private CancellationTokenSource? _versionRequest;
    private readonly CancellationTokenSource _windowLifetime = new();
    private AppVersion[] _availableVersions = [];
    // The alias is a picker entry only. Sources and installation markers always use a concrete release.
    private bool LatestSelected => Versions.SelectedIndex == 0 && _availableVersions.Length > 0;
    private AppVersion? SelectedRelease => LatestSelected ? _availableVersions[0] : Versions.SelectedItem as AppVersion;
    private string? _versionError;
    private readonly Dictionary<CatalogFeed, CancellationTokenSource> _feedLoads = [];
    private IReadOnlyList<InstalledApp> _installed = [];
    private bool _changingLocations;
    private bool _refreshingResults;

    public MainWindow() : this(HubSettings.DefaultFile, new HttpClientHandler(),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimpleAppHub", "Cache", "Catalogs"))
    {
#if BUILT_IN_UPDATES
        AttachHubUpdates();
#endif
    }

#if BUILT_IN_UPDATES
    internal void AttachHubUpdates(Func<CancellationToken, Task<SimpleUpdate.Integrations.UpdateButton.Offer?>>? check = null)
    {
        HubUpdates.IsVisible = true;
        SimpleUpdate.Integrations.UpdateButton.Attach(this, HubUpdates,
            "SimpleAppHub will close and restart. Save your work in any apps launched from the hub before continuing.", check);
    }
#endif

    internal MainWindow(string settingsFile, HttpMessageHandler handler, string? cacheDirectory = null, AppInstaller? installer = null)
    {
        _installer = installer ?? new AppInstaller();
        _settingsFile = settingsFile;
        _catalogCacheDirectory = cacheDirectory ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsFile))!, "catalog-cache");
        _client = new HttpClient(handler);
        _cookies = handler is HttpClientHandler { UseCookies: true } http ? http.CookieContainer : null;
        InitializeComponent();
        _pluginStore = new PluginStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsFile))!, "Plugins"));
        WirePluginPage();
        Title += $" v{HubRelease.Current}";
        Channels.ItemsSource = Enum.GetValues<ReleaseChannel>();
        Channels.SelectedItem = ReleaseChannel.Release;
        Search.TextChanged += (_, _) => FilterApps();
        Categories.SelectionChanged += (_, _) => { if (!_refreshingResults) FilterApps(); };
        Apps.SelectionChanged += async (_, _) => { if (!_refreshingResults) await LoadVersionsAsync(); };
        Channels.SelectionChanged += async (_, _) => await LoadVersionsAsync();
        Versions.SelectionChanged += (_, _) => SelectPackages();
        Packages.SelectionChanged += (_, _) => RefreshActions();
        Library.SelectionChanged += (_, _) => RefreshActions();
        Install.Click += async (_, _) => await ManageAsync(Operation.Install);
        Repair.Click += async (_, _) => await ManageAsync(Operation.Repair);
        Update.Click += async (_, _) => await ManageAsync(Operation.Update);
        UpdateAllApps.Click += async (_, _) => await RunAsync(() => UpdateTrackedAsync());
        Uninstall.Click += async (_, _) => await UninstallAsync(Library.SelectedItem as InstalledApp);
        CatalogUninstall.Click += async (_, _) => await UninstallAsync(CatalogUninstallTarget());
        Launch.Click += async (_, _) => await RunAsync(LaunchAsync);
        CatalogList.SelectionChanged += (_, _) =>
        {
            CatalogAddress.Text = CatalogList.SelectedItem is CatalogFeed { IsSample: false } feed ? feed.AddressText : "";
            RefreshActions();
        };
        CatalogAddress.TextChanged += (_, _) => RefreshActions();
        AddCatalog.Click += async (_, _) => await RunAsync(() => SaveAddressAsync(null));
        EditCatalog.Click += async (_, _) =>
        {
            if (CatalogList.SelectedItem is CatalogFeed { IsSample: false } feed)
                await RunAsync(() => SaveAddressAsync(feed));
        };
        ReloadCatalog.Click += async (_, _) =>
        {
            if (CatalogList.SelectedItem is CatalogFeed feed) await LoadConfiguredFeedAsync(feed, revalidate: true);
        };
        RemoveCatalog.Click += async (_, _) => await RunAsync(RemoveCatalogAsync);
        RestoreDefaultCatalog.Click += async (_, _) => await RestoreDefaultCatalogAsync();
        AddRoot.Click += async (_, _) => await RunAsync(AddRootAsync);
        RemoveRoot.Click += async (_, _) => await RunAsync(RemoveRootAsync);
        Location.SelectionChanged += async (_, _) =>
        {
            if (!_changingLocations && Location.SelectedItem is string root && root != _settings.ActiveRoot)
                await RunAsync(() => ChangeLocationsAsync(_settings with { ActiveRoot = root }));
        };
        Opened += async (_, _) => await InitializeAsync();
#if !BUILT_IN_UPDATES
        Opened += async (_, _) =>
        {
            try
            {
                if (await HubRelease.CheckForNewerReleaseAsync(_client) is { } latest && IsVisible)
                {
                    HubReleaseNotice.Text = $"SimpleAppHub v{latest} is available. Update through your store or package manager.";
                    HubReleaseNotice.IsVisible = true;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            {
                Trace.TraceInformation("Hub version check: {0}", ex.Message);
            }
        };
#endif
        Closed += (_, _) =>
        {
            _windowLifetime.Cancel();
            _versionRequest?.Cancel();
            CancelFeedLoads(_feedLoads.Keys);
            _client.Dispose();
            _pluginStore.Dispose();
        };
        RefreshActions();
    }

    private async Task InitializeAsync()
    {
        string? settingsError = null;
        try { _settings = HubSettings.Load(_settingsFile, warning => settingsError = warning); }
        catch (Exception ex) { settingsError = $"Using default settings: {ex.Message}"; }
        ShowLocations();
        ConfigureJsonFeeds();
        await RunAsync(async () =>
        {
            // Select the bundled sample first, regardless of which custom file reads fastest.
            if (_feeds.Count > 0) await LoadConfiguredFeedAsync(_feeds[0]);
            await Task.WhenAll(_feeds.Skip(1).Where(f => f.Address.IsFile).Select(f => LoadConfiguredFeedAsync(f)));
            LoadPlugins();
            await RegisterExistingMenusAsync([_settings.ActiveRoot]);
            await RefreshInstalledAsync();
        });
        Status.Text = string.Join("  ", new[] { settingsError, Status.Text }.Where(s => !string.IsNullOrEmpty(s)));
        // A slow remote catalog or secondary install location should not hold the window disabled.
        var otherRoots = _settings.Roots.Where(r => !HubSettings.PathComparer.Equals(r, _settings.ActiveRoot)).ToArray();
        await Task.WhenAll(AllFeeds.Where(f => !f.Address.IsFile).ToArray().Select(f => LoadConfiguredFeedAsync(f))
            .Append(RegisterExistingMenusAsync(otherRoots)));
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

    private CatalogFeed CreateFeed(Uri address) => new(address, () => new CodeReposSource(_client, address, _catalogCacheDirectory, cookies: _cookies));

    private void ConfigureJsonFeeds()
    {
        CancelFeedLoads(_feeds);
        _feeds.Clear();
        if (_settings.CodeReposEnabled)
        {
            _feeds.Add(CreateFeed(HubSettings.SampleCatalog));
            _feeds.AddRange(_settings.Catalogs.Select(address => CreateFeed(HubSettings.ParseCatalog(address))));
        }
        CatalogControls.IsVisible = _settings.CodeReposEnabled;
        CatalogsDisabledNotice.IsVisible = !_settings.CodeReposEnabled;
        ShowCatalogs(_feeds.FirstOrDefault());
    }

    private void CancelFeedLoads(IEnumerable<CatalogFeed> feeds)
    {
        foreach (var feed in feeds.ToArray())
            if (_feedLoads.TryGetValue(feed, out var request)) request.Cancel();
    }

    private async Task LoadConfiguredFeedAsync(CatalogFeed feed, bool revalidate = false)
    {
        if (feed.IsLoading || !AllFeeds.Contains(feed)) return;
        using var request = new CancellationTokenSource();
        _feedLoads.Add(feed, request);
        feed.IsLoading = true;
        feed.LoadError = null;
        ShowCatalogStatus();
        try
        {
            await feed.ReloadAsync(revalidate, request.Token);
            if (AllFeeds.Contains(feed)) RefreshCatalogApps();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { feed.LoadError = $"Could not load {feed.Label}: {ex.Message}"; }
        finally
        {
            feed.IsLoading = false;
            _feedLoads.Remove(feed);
            ShowCatalogStatus();
        }
    }

    private void ShowCatalogStatus()
    {
        var messages = AllFeeds.Select(f => f.IsLoading ? $"Loading {f.Label}…" : f.LoadError).OfType<string>();
        CatalogStatus.Text = string.Join(Environment.NewLine, messages);
        CatalogStatus.IsVisible = CatalogStatus.Text.Length > 0;
        ToolTip.SetTip(CatalogStatus, CatalogStatus.Text);
        RefreshActions();
    }

    private async Task SaveAddressAsync(CatalogFeed? original)
    {
        if (!_settings.CodeReposEnabled) return;
        var address = HubSettings.ParseCatalog(CatalogAddress.Text ?? "");
        var existing = _feeds.FirstOrDefault(f => HubSettings.SameCatalog(f.Address, address));
        if (existing != null)
        {
            if (original == null) CatalogList.SelectedItem = existing;
            Status.Text = $"{existing.Label} is already in the catalog list.";
            return;
        }
        var feed = CreateFeed(address);
        Status.Text = $"Loading {feed.Label}…";
        await feed.ReloadAsync();
        if (original == null)
        {
            SaveCatalogs(_feeds.Append(feed));
            _feeds.Add(feed);
        }
        else
        {
            SaveCatalogs(_feeds.Select(f => f == original ? feed : f));
            _feeds[_feeds.IndexOf(original)] = feed;
        }
        ShowCatalogs(feed);
        Status.Text = original == null ? $"Added {feed.Label}." : $"Changed {original.Label} to {feed.Label}.";
    }

    private Task RemoveCatalogAsync()
    {
        if (_settings.CodeReposEnabled && CatalogList.SelectedItem is CatalogFeed { IsSample: false } feed)
        {
            SaveCatalogs(_feeds.Where(f => f != feed));
            _feeds.Remove(feed);
            ShowCatalogs(_feeds[0]);
            Status.Text = $"Removed {feed.Label}. Installed apps were kept.";
        }
        return Task.CompletedTask;
    }

    private bool HasDefaultCatalog => _feeds.Any(f => HubSettings.SameCatalog(f.Address, HubSettings.DefaultCatalog));

    private async Task RestoreDefaultCatalogAsync()
    {
        if (!_settings.CodeReposEnabled || HasDefaultCatalog) return;
        var feed = CreateFeed(HubSettings.DefaultCatalog);
        // Restoring is a settings change: it should succeed even if GitHub is offline.
        try { SaveCatalogs(_feeds.Append(feed)); }
        catch (Exception ex) { Status.Text = $"Could not restore the default catalog: {ex.Message}"; return; }
        _feeds.Add(feed);
        ShowCatalogs(feed);
        Status.Text = "Default catalog restored.";
        await LoadConfiguredFeedAsync(feed);
    }

    private void SaveCatalogs(IEnumerable<CatalogFeed> feeds)
    {
        var next = _settings with { Catalogs = feeds.Where(f => !f.IsSample).Select(f => f.Address.AbsoluteUri).ToArray() };
        next.Save(_settingsFile);
        _settings = next;
    }

    private void ShowCatalogs(CatalogFeed? selected)
    {
        CatalogList.ItemsSource = _feeds.ToArray();
        CatalogList.SelectedItem = selected;
        RestoreDefaultCatalog.IsVisible = _settings.CodeReposEnabled && !HasDefaultCatalog;
        RefreshCatalogApps();
        ShowCatalogStatus();
    }

    private void RefreshCatalogApps()
    {
        string? category = Categories.SelectedIndex > 0 ? Categories.SelectedItem as string : null;
        var categories = new[] { "All categories" }.Concat(AllFeeds.SelectMany(f => f.Apps).Select(e => e.App.Category)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)).ToArray();
        _refreshingResults = true;
        try
        {
            Categories.ItemsSource = categories;
            Categories.SelectedIndex = category == null ? 0 : Math.Max(0, Array.IndexOf(categories, category));
        }
        finally { _refreshingResults = false; }
        FilterApps();
    }

    private void FilterApps()
    {
        string query = Search.Text?.Trim() ?? "";
        string? category = Categories.SelectedIndex > 0 ? Categories.SelectedItem as string : null;
        var matches = AllFeeds.SelectMany(f => f.Apps).Where(e =>
            (category is null || string.Equals(e.App.Category, category, StringComparison.OrdinalIgnoreCase)) &&
            (e.App.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || e.App.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase)
             || e.App.Description.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        var previous = Apps.SelectedItem as CatalogApp;
        _refreshingResults = true;
        try
        {
            Apps.ItemsSource = matches;
            Apps.SelectedItem = matches.FirstOrDefault(e => e.Feed == previous?.Feed && e.App.Id == previous.App.Id) ?? matches.FirstOrDefault();
        }
        finally { _refreshingResults = false; }
        if (Apps.SelectedItem != previous) _ = LoadVersionsAsync();
        ResultCount.Text = matches.Length switch { 0 => "No matching apps", 1 => "1 app", _ => $"{matches.Length} apps" };
    }

    private async Task LoadVersionsAsync()
    {
        _versionRequest?.Cancel();
        _versionRequest = null;
        _versionError = null;
        var entry = Apps.SelectedItem as CatalogApp;
        ShowVersions([]);
        if (entry == null || Channels.SelectedItem is not ReleaseChannel channel) return;
        using var request = new CancellationTokenSource();
        _versionRequest = request;
        RefreshActions();
        try
        {
            var versions = await entry.Feed.Source.GetVersionsAsync(entry.App, channel, request.Token);
            if (_versionRequest == request && !request.IsCancellationRequested) ShowVersions(versions);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_versionRequest == request && !request.IsCancellationRequested)
                _versionError = $"Could not load {channel} versions: {ex.Message}";
        }
        finally
        {
            if (_versionRequest == request) { _versionRequest = null; RefreshActions(); }
        }
    }

    private void ShowVersions(IReadOnlyList<AppVersion> versions)
    {
        _availableVersions = versions.Where(v => Equals(v.Channel, Channels.SelectedItem) && v.Packages.Count > 0).ToArray();
        AppVersion[] choices = _availableVersions.Length == 0 ? [] : [_availableVersions[0] with { Version = "latest" }, .. _availableVersions];
        Versions.ItemsSource = choices;
        Versions.SelectedIndex = _availableVersions.Length == 0 ? -1 : 0;
        SelectPackages();
    }

    private void SelectPackages()
    {
        var version = SelectedRelease;
        var packages = version?.Packages;
        var tracked = LatestSelected && Apps.SelectedItem is CatalogApp entry ? SelectedSlot(entry) : null;
        Packages.ItemsSource = packages;
        Packages.SelectedItem = (tracked != null && version != null ? LatestPackages.Match(tracked, version) : null)
            ?? packages?.FirstOrDefault(p => p.PlatformWarning is null) ?? packages?.FirstOrDefault();
        RefreshActions();
    }

    private IEnumerable<InstalledApp> InstallsFor(CatalogApp entry) => _installed.Where(i => i.AppId == entry.App.Id &&
        (i.CatalogKey == entry.Feed.Key || (!i.IsLatest && i.CatalogKey == null && HubSettings.PathComparer.Equals(i.Name, entry.App.Name))));

    private IEnumerable<InstalledApp> SelectedSlots(CatalogApp entry) => SelectedRelease is not { } release ? [] :
        InstallsFor(entry).Where(i => HubSettings.PathComparer.Equals(i.Root, _settings.ActiveRoot) &&
            (LatestSelected ? i.TrackedChannel == release.Channel : !i.IsLatest && i.Version == release.Version));

    private InstalledApp? SelectedSlot(CatalogApp entry) => SelectedSlots(entry).FirstOrDefault();

    // A legacy pin without a catalog key can still be repaired by name, but only Installed can
    // unambiguously remove it. Never guess between two matching installations after an app rename.
    private InstalledApp? CatalogUninstallTarget() => Apps.SelectedItem is CatalogApp entry &&
        SelectedSlots(entry).Where(i => i.CatalogKey == entry.Feed.Key).Take(2).ToArray() is [var app] ? app : null;

    private (AppVersion Version, AppPackage Package)? TrackedRepair(InstalledApp slot) =>
        _availableVersions.FirstOrDefault(v => v.Version == slot.Version && v.Channel == slot.TrackedChannel) is { } version &&
        LatestPackages.Match(slot, version) is { } package ? (version, package) : null;

    private void RefreshActions()
    {
        var entry = Apps.SelectedItem as CatalogApp;
        var version = SelectedRelease;
        var package = Packages.SelectedItem as AppPackage;
        var slot = entry == null ? null : SelectedSlot(entry);
        bool Occupied(string? folder) => folder != null && _installed.Any(i =>
            HubSettings.PathComparer.Equals(i.Name, entry?.App.Name) && HubSettings.PathComparer.Equals(i.FolderName, folder));
        bool occupied = Occupied(LatestSelected && version != null ? InstalledApp.LatestFolder(version.Channel) : version?.Version);
        Install.IsEnabled = package != null && slot == null && !occupied;
        Repair.IsEnabled = slot != null && (slot.IsLatest ? TrackedRepair(slot) != null : package != null);
        CatalogUninstall.IsVisible = CatalogUninstallTarget() != null;
        var newest = _availableVersions.FirstOrDefault();
        Update.IsEnabled = LatestSelected ? slot != null : entry != null && newest != null && InstallsFor(entry).Any(i => !i.IsLatest)
            && !Occupied(newest.Version);
        var libraryApp = Library.SelectedItem as InstalledApp;
        Uninstall.IsEnabled = libraryApp != null;
        Launch.IsEnabled = libraryApp != null && File.Exists(libraryApp.LaunchFile);
        InstalledMenuWarning.Text = libraryApp?.MenuWarning;
        InstalledMenuWarning.IsVisible = libraryApp?.MenuWarning != null;
        RemoveRoot.IsEnabled = _settings.Roots.Length > 1;
        AddCatalog.IsEnabled = !string.IsNullOrWhiteSpace(CatalogAddress.Text);
        EditCatalog.IsEnabled = AddCatalog.IsEnabled && CatalogList.SelectedItem is CatalogFeed { IsSample: false } selected
            && selected.AddressText != CatalogAddress.Text?.Trim();
        ReloadCatalog.IsEnabled = CatalogList.SelectedItem is CatalogFeed { IsLoading: false };
        RemoveCatalog.IsEnabled = CatalogList.SelectedItem is CatalogFeed { IsSample: false };
        PackageNote.Text = _versionRequest != null ? "Loading versions…"
            : package == null ? _versionError ?? "No package for this operating system in this channel."
            : slot == null && occupied ? "This version folder is already in use."
            : package.PlatformWarning ?? (LatestSelected
                ? (slot == null ? $"Install {version?.Version} and track the latest {version?.Channel} release." :
                                  $"Tracking {version?.Channel}. Installed: {slot.Version}. Latest offered: {version?.Version}.")
                : slot != null ? "This version is installed at the selected location." : "Ready to install at the selected location.");
    }

    private enum Operation { Install, Repair, Update }

    private Task ManageAsync(Operation operation) => RunAsync(async () =>
    {
        if (Apps.SelectedItem is not CatalogApp entry) return;
        var app = entry.App;
        var source = entry.Feed.Source;
        if (operation == Operation.Update)
        {
            if (LatestSelected)
            {
                if (SelectedSlot(entry) is { IsLatest: true } tracked) await UpdateTrackedAsync(tracked);
                return;
            }
            Versions.SelectedIndex = 1; // Existing pinned update: install the newest numbered version side by side.
        }
        if (SelectedRelease is not AppVersion version || Packages.SelectedItem is not AppPackage package) return;
        if (operation == Operation.Repair && SelectedSlot(entry) is { } existing)
        {
            app = app with { Name = existing.Name };
            if (existing.IsLatest)
            {
                if (TrackedRepair(existing) is not { } target) return;
                (version, package) = target;
            }
        }
        var request = new InstallRequest(app, version, package, _settings.ActiveRoot) { CatalogKey = entry.Feed.Key, TrackLatest = LatestSelected };
        if (package.PlatformWarning is { } warning && !await ConfirmAsync("Package compatibility", warning, "Continue")) return;
        Status.Text = $"Working on {app.Name} {version.Version}…";
        try
        {
            switch (operation)
            {
                case Operation.Install: await _installer.InstallAsync(request, source); break;
                case Operation.Update: await _installer.UpdateAsync(request, source); break;
                case Operation.Repair: await _installer.RepairAsync(request, source); break;
            }
        }
        finally { await RefreshInstalledAsync(); }
        var installed = _installed.FirstOrDefault(i => i.AppId == app.Id && i.CatalogKey == request.CatalogKey &&
            i.Name == app.Name && i.Version == version.Version && i.TrackedChannel == (request.TrackLatest ? version.Channel : (ReleaseChannel?)null));
        Status.Text = $"{app.Name} {version.Version} is installed." + (installed?.MenuWarning is { } note ? $" {note}" : "");
    });

    private async Task RefreshInstalledAsync()
    {
        var previous = Library.SelectedItem as InstalledApp;
        _installed = [];
        Library.ItemsSource = _installed;
        InstalledCount.Text = "No installations loaded.";
        _installed = await Task.Run(() => _installer.ListInstalled(_settings.ActiveRoot));
        Library.ItemsSource = _installed;
        Library.SelectedItem = _installed.FirstOrDefault(a => a.AppId == previous?.AppId && a.CatalogKey == previous.CatalogKey
            && a.Name == previous.Name && a.FolderName == previous.FolderName) ?? _installed.FirstOrDefault();
        InstalledCount.Text = _installed.Count switch
        {
            0 => "No versions installed at this location", 1 => "1 installed version", _ => $"{_installed.Count} installed versions"
        };
        if (LatestSelected) SelectPackages();
        else RefreshActions();
    }

    private Task RegisterExistingMenusAsync(IEnumerable<string> roots)
    {
        var policies = _feeds.ToDictionary(f => f.Key, _ => AppMenuPolicy.ManifestOrCatalog);
        foreach (var feed in _pluginFeeds.Values)
        {
            try { policies[feed.Key] = feed.Source.MenuPolicy; }
            catch (Exception ex) { Trace.TraceWarning($"Could not check the menu policy for {feed.Label}: {ex.Message}"); }
        }
        var token = _windowLifetime.Token;
        return Task.Run(async () =>
        {
            foreach (var root in roots)
                try { await _installer.RegisterExistingMenusAsync(root, policies, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { Trace.TraceWarning($"Could not check installed menu items in '{root}': {ex.Message}"); }
        });
    }

    private async void UninstallInstalled_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: InstalledApp app }) await UninstallAsync(app);
    }

    private Task UninstallAsync(InstalledApp? app)
    {
        if (app == null) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            string label = app.IsLatest ? $"{app.FolderName} ({app.Version})" : $"{app.Version} (pinned)";
            string target = $"{app.Name} {label} from {app.Root}";
            if (!await ConfirmAsync("Uninstall version", $"Remove {target}?", "Uninstall"))
            {
                Status.Text = $"Canceled removal of {target}.";
                return;
            }
            try { await _installer.UninstallAsync(app); }
            finally { await RefreshInstalledAsync(); }
            Status.Text = $"Removed {target}.";
        });
    }

    private Task LaunchAsync()
    {
        if (Library.SelectedItem is InstalledApp app)
        {
            string directory = Path.Combine(app.Root, app.Name, app.FolderName);
            if (!File.Exists(app.LaunchFile)) throw new FileNotFoundException("Launch file missing. Repair this version from the Catalog tab.");
            Process.Start(new ProcessStartInfo(app.LaunchFile) { WorkingDirectory = directory, UseShellExecute = true })?.Dispose();
            Status.Text = $"Opened {app.Name} {app.Version}.";
        }
        return Task.CompletedTask;
    }

    private Task<bool> ConfirmAsync(string title, string message, string action)
    {
        var dialog = new Window { Title = title, Icon = Icon, Width = 430, SizeToContent = SizeToContent.Height, CanResize = false,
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
        var added = next.Roots.Except(_settings.Roots, HubSettings.PathComparer).ToArray();
        try
        {
            next.Save(_settingsFile);
            _settings = next;
        }
        finally { ShowLocations(); }
        if (added.Length > 0) await RegisterExistingMenusAsync(added);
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