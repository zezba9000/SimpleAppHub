using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.Blender;
using SimpleAppHub.Plugin.Krita;
using SimpleAppHub.Services;

namespace SimpleAppHub;

public partial class MainWindow
{
    private sealed class PluginItem(string id, string name, IPlugin? instance, string description, bool? builtInEnabled = null)
    {
        public string Id { get; } = id.ToLowerInvariant();
        public string Name { get; } = name;
        public IPlugin? Instance { get; } = instance;
        public string Description { get; } = description;
        // Null for a user-installed ZIP; built-ins always have a row, even when disabled.
        public bool? BuiltInEnabled { get; } = builtInEnabled;
        public string? Error { get; set; }
        public override string ToString() => Error != null ? $"{Name} (needs attention)" : BuiltInEnabled switch
        {
            true => $"{Name} (built-in, enabled)",
            false => $"{Name} (built-in, disabled)",
            _ => Name
        };
    }

    private readonly PluginStore _pluginStore;
    private readonly List<PluginItem> _plugins = [];
    private readonly Dictionary<string, CatalogFeed> _pluginFeeds = new(StringComparer.OrdinalIgnoreCase);
    private Func<Dictionary<string, string>>? _readPluginEdits;
    private bool _changingPluginList;

    private void WirePluginPage()
    {
        PluginList.SelectionChanged += (_, _) => { if (!_changingPluginList) ShowPlugin(); };
        PluginPath.TextChanged += (_, _) => InstallPlugin.IsEnabled = !string.IsNullOrWhiteSpace(PluginPath.Text);
        InstallPlugin.IsEnabled = false;
        BrowsePlugin.Click += async (_, _) => await RunAsync(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a SimpleAppHub plugin",
                FileTypeFilter = [new FilePickerFileType("Plugin ZIP") { Patterns = ["*.zip"] }]
            });
            if (files.FirstOrDefault() is { } file) PluginPath.Text = file.TryGetLocalPath()
                ?? throw new IOException("Choose a plugin ZIP on the local filesystem.");
        });
        InstallPlugin.Click += async (_, _) => await RunAsync(InstallPluginAsync);
        RemovePlugin.Click += async (_, _) => await RunAsync(RemovePluginAsync);
        ToggleBuiltIn.Click += async (_, _) =>
        {
            try { await ToggleBuiltInAsync(); }
            catch (Exception ex) { Status.Text = ex.Message; }
        };
        ReloadPlugin.Click += async (_, _) =>
        {
            if (PluginList.SelectedItem is PluginItem item)
                await LoadPluginSourceAsync(item.Id, revalidate: true);
        };
        SavePluginSettings.Click += async (_, _) => await RunAsync(SavePluginSettingsAsync);
    }

    private PluginItem BlenderItem() => new("blender", "Blender", _settings.BlenderEnabled ? new BlenderSource(_client) : null,
        "Provides portable Blender builds from blender.org. Disabling this source leaves installed versions in your library.", _settings.BlenderEnabled);

    private PluginItem KritaItem() => new("krita", "Krita", _settings.KritaEnabled ? new KritaSource(_client) : null,
        "Provides Krita’s portable Windows ZIPs and Linux AppImages from KDE. Disabling this source keeps your installed versions.", _settings.KritaEnabled);

    private PluginItem CodeReposItem() => new("coderepos", "Code Repos", null,
        "Provides the bundled sample and JSON catalogs. Disabling this source keeps your saved catalog addresses and installed apps.", _settings.CodeReposEnabled);

    private void LoadPlugins()
    {
        AddPlugin(CodeReposItem());
        AddPlugin(BlenderItem());
        AddPlugin(KritaItem());
        try
        {
            foreach (var installed in _pluginStore.Load()) AddPlugin(ExternalItem(installed));
        }
        finally { ShowPluginList("blender"); }
    }

    private static PluginItem ExternalItem(InstalledPlugin entry) =>
        new(entry.Id, entry.Name, entry.Instance, entry.Instance is IAppSourcePlugin ? "Installed catalog source." : "Installed plugin.")
            { Error = entry.Error };

    private Dictionary<string, string> EffectiveSettings(PluginItem item, IReadOnlyList<PluginSetting> fields)
    {
        _settings.PluginValues.TryGetValue(item.Id, out var saved);
        return fields.ToDictionary(f => f.Key, f => saved?.GetValueOrDefault(f.Key) ?? f.DefaultValue);
    }

    private void AddPlugin(PluginItem item)
    {
        int index = _plugins.FindIndex(p => p.Id == item.Id);
        if (index >= 0) _plugins[index] = item;
        else _plugins.Add(item);
        try
        {
            if (item.Instance is IPluginSettings provider)
                provider.ApplySettings(EffectiveSettings(item, provider.Settings));
            if (item.Instance is IAppSourcePlugin source) _pluginFeeds.Add(item.Id, new CatalogFeed(source));
        }
        catch (Exception ex) { item.Error = ex.Message; }
    }

    private void ShowPluginList(string? selected)
    {
        _changingPluginList = true;
        try
        {
            PluginList.ItemsSource = _plugins.ToArray();
            PluginList.SelectedItem = _plugins.FirstOrDefault(p => string.Equals(p.Id, selected, StringComparison.OrdinalIgnoreCase)) ?? _plugins.FirstOrDefault();
        }
        finally { _changingPluginList = false; }
        ShowPlugin();
    }

    private void ShowPlugin()
    {
        var item = PluginList.SelectedItem as PluginItem;
        PluginHeading.Text = item?.Name ?? "Select a plugin";
        PluginDetails.Text = item?.Error ?? item?.Description;
        ToggleBuiltIn.IsVisible = item?.BuiltInEnabled != null;
        ToggleBuiltIn.Content = item?.BuiltInEnabled == true ? "Disable plugin" : "Enable plugin";
        RemovePlugin.IsVisible = item is { BuiltInEnabled: null };
        ReloadPlugin.IsVisible = item != null && _pluginFeeds.ContainsKey(item.Id);
        PluginSettingsPage.IsVisible = item?.Instance is IPluginSettings;
        PluginFields.Children.Clear();
        _readPluginEdits = null;
        SavePluginSettings.IsVisible = false;
        if (item?.Instance is not IPluginSettings provider) return;
        try
        {
            var fields = provider.Settings;
            var values = EffectiveSettings(item, fields);
            if (provider is IPluginSettingsPage<Control> custom)
            {
                PluginFields.Children.Add(custom.CreateSettingsPage(values));
                _readPluginEdits = () => new(values);
                SavePluginSettings.IsVisible = fields.Count > 0;
                return;
            }
            var inputs = new Dictionary<string, TextBox>();
            foreach (var field in fields)
            {
                PluginFields.Children.Add(new TextBlock { Text = field.Label, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrEmpty(field.Description))
                    PluginFields.Children.Add(new TextBlock { Text = field.Description, TextWrapping = TextWrapping.Wrap });
                var input = new TextBox { Text = values[field.Key] };
                inputs.Add(field.Key, input);
                PluginFields.Children.Add(input);
            }
            if (fields.Count == 0) PluginFields.Children.Add(new TextBlock { Text = "No settings for this plugin." });
            _readPluginEdits = () => inputs.ToDictionary(pair => pair.Key, pair => pair.Value.Text ?? "");
            SavePluginSettings.IsVisible = fields.Count > 0;
        }
        catch (Exception ex) { PluginDetails.Text = $"Cannot display plugin settings: {ex.Message}"; }
    }

    private Task LoadPluginSourceAsync(string id, bool revalidate = false) => _pluginFeeds.TryGetValue(id, out var feed)
        ? LoadConfiguredFeedAsync(feed, revalidate) : Task.CompletedTask;

    private async Task SavePluginSettingsAsync()
    {
        if (PluginList.SelectedItem is not PluginItem { Instance: IPluginSettings provider } item || _readPluginEdits == null) return;
        var previous = EffectiveSettings(item, provider.Settings);
        var values = _readPluginEdits();
        var next = _settings with { PluginValues = new(_settings.PluginValues) { [item.Id] = values } };
        provider.ApplySettings(values);
        try { next.Save(_settingsFile); }
        catch
        {
            provider.ApplySettings(previous);
            throw;
        }
        _settings = next;
        item.Error = null;
        if (item.Instance is IAppSourcePlugin source)
        {
            // Replace the feed so a late response from the old configuration cannot restore old apps.
            _pluginFeeds[item.Id] = new CatalogFeed(source);
            RefreshCatalogApps();
            await LoadPluginSourceAsync(item.Id, revalidate: true);
        }
        ShowPluginList(item.Id);
        Status.Text = $"{item.Name} settings saved.";
    }

    private async Task InstallPluginAsync()
    {
        var path = PluginPath.Text?.Trim() ?? "";
        var installed = await Task.Run(() => _pluginStore.Install(path));
        AddPlugin(ExternalItem(installed));
        PluginPath.Text = "";
        ShowPluginList(installed.Id);
        Status.Text = $"Installed {installed.Name}.";
        await LoadPluginSourceAsync(installed.Id);
    }

    private async Task ToggleBuiltInAsync()
    {
        if (PluginList.SelectedItem is not PluginItem { BuiltInEnabled: bool current } item) return;
        bool enabled = !current;
        var next = item.Id switch
        {
            "blender" => _settings with { BlenderEnabled = enabled },
            "krita" => _settings with { KritaEnabled = enabled },
            "coderepos" => _settings with { CodeReposEnabled = enabled },
            _ => throw new InvalidOperationException($"Unknown built-in plugin '{item.Id}'.")
        };
        next.Save(_settingsFile);
        _settings = next;
        if (item.Id == "coderepos")
        {
            ConfigureJsonFeeds();
            AddPlugin(CodeReposItem());
        }
        else
        {
            if (_pluginFeeds.Remove(item.Id, out var old)) CancelFeedLoads([old]);
            AddPlugin(item.Id == "krita" ? KritaItem() : BlenderItem());
            RefreshCatalogApps();
            ShowCatalogStatus();
        }
        ShowPluginList(item.Id);
        Status.Text = $"{item.Name} {(enabled ? "enabled" : "disabled")}.";
        // A slow remote must not prevent disabling the source again or using Settings.
        if (enabled)
        {
            if (item.Id == "coderepos")
                await Task.WhenAll(_feeds.ToArray().Select(f => LoadConfiguredFeedAsync(f)));
            else await LoadPluginSourceAsync(item.Id);
        }
    }

    private async Task RemovePluginAsync()
    {
        if (PluginList.SelectedItem is not PluginItem { BuiltInEnabled: null } item ||
            !await ConfirmAsync("Remove plugin", $"Remove {item.Name}? Its installed apps and saved settings will be kept.", "Remove")) return;
        _pluginStore.Remove(item.Id);
        _plugins.Remove(item);
        if (_pluginFeeds.Remove(item.Id, out var old)) CancelFeedLoads([old]);
        ShowPluginList(null);
        RefreshCatalogApps();
        ShowCatalogStatus();
        Status.Text = $"Removed {item.Name}. Installed apps were kept.";
    }
}
