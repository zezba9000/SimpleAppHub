using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SimpleAppHub.Plugin;
using SimpleAppHub.Plugin.Blender;
using SimpleAppHub.Services;

namespace SimpleAppHub;

public partial class MainWindow
{
    private sealed class PluginItem(string id, string name, IPlugin? instance, string description)
    {
        public string Id { get; } = id.ToLowerInvariant();
        public string Name { get; } = name;
        public IPlugin? Instance { get; } = instance;
        public string Description { get; } = description;
        public string? Error { get; set; }
        public override string ToString() => Error != null ? $"{Name} (needs attention)" : Id switch
        {
            "coderepos" => $"{Name} (required)",
            "blender" when Instance == null => $"{Name} (available)",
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
        RestoreBlender.Click += async (_, _) => await RunAsync(async () =>
        {
            SetBlenderEnabled(true);
            await LoadPluginSourceAsync("blender");
            Status.Text = "Blender plugin installed.";
        });
        ReloadPlugin.Click += async (_, _) =>
        {
            if (PluginList.SelectedItem is PluginItem item)
                await LoadPluginSourceAsync(item.Id, revalidate: true);
        };
        SavePluginSettings.Click += async (_, _) => await RunAsync(SavePluginSettingsAsync);
    }

    private PluginItem BlenderItem() => new("blender", "Blender", _settings.BlenderEnabled ? new BlenderSource(_client) : null,
        "Provides portable Blender releases from blender.org. Removing this source leaves installed Blender versions in your library.");

    private void LoadPlugins()
    {
        _plugins.Add(new("coderepos", "Code Repos", null, "Provides the bundled sample and JSON catalogs. Manage catalog addresses in Settings."));
        AddPlugin(BlenderItem());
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
        _plugins.Add(item);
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
        RestoreBlender.IsVisible = item is { Id: "blender", Instance: null };
        RemovePlugin.IsVisible = item != null && item.Id != "coderepos" && !RestoreBlender.IsVisible;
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

    private void SetBlenderEnabled(bool enabled)
    {
        var next = _settings with { BlenderEnabled = enabled };
        next.Save(_settingsFile);
        _settings = next;
        _plugins.RemoveAll(p => p.Id == "blender");
        _pluginFeeds.Remove("blender");
        AddPlugin(BlenderItem());
        ShowPluginList("blender");
    }

    private async Task RemovePluginAsync()
    {
        if (PluginList.SelectedItem is not PluginItem item || item.Id == "coderepos" ||
            !await ConfirmAsync("Remove plugin", $"Remove {item.Name}? Its installed apps and saved settings will be kept.", "Remove")) return;
        if (item.Id == "blender") SetBlenderEnabled(false);
        else
        {
            _pluginStore.Remove(item.Id);
            _plugins.Remove(item);
            _pluginFeeds.Remove(item.Id);
            ShowPluginList(null);
        }
        RefreshCatalogApps();
        ShowCatalogStatus();
        Status.Text = $"Removed {item.Name}. Installed apps were kept.";
    }
}
