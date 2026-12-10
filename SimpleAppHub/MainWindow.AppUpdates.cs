using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub;

public partial class MainWindow
{
    private async void UpdateInstalled_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: InstalledApp { IsLatest: true } app })
            await RunAsync(() => UpdateTrackedAsync(app));
    }

    // Both buttons resolve from the installed marker, never the active catalog selection or root.
    private async Task UpdateTrackedAsync(InstalledApp? single = null)
    {
        var token = _windowLifetime.Token;
        var installs = new List<InstalledApp>();
        var problems = new List<string>();
        int updated = 0, current = 0, skipped = 0;
        string? singleResult = null;
        Status.Text = single == null ? "Checking latest installations…" : $"Checking {single.Name}…";
        if (single != null) installs.Add(single);
        else
        {
            foreach (var root in _settings.Roots)
            {
                token.ThrowIfCancellationRequested();
                try { installs.AddRange((await Task.Run(() => _installer.ListInstalled(root), token)).Where(i => i.IsLatest)); }
                catch (Exception ex) when (!token.IsCancellationRequested) { problems.Add($"{root}: {ex.Message}"); }
            }
        }

        foreach (var group in installs.GroupBy(i => i.CatalogKey))
        {
            token.ThrowIfCancellationRequested();
            var feed = AllFeeds.FirstOrDefault(f => f.Key == group.Key);
            try
            {
                if (feed == null) throw new InvalidOperationException("The original source is disabled or has been removed.");
                await feed.ReloadAsync(revalidate: true, cancellationToken: token);
                // An offline cache can still be browsed, but cannot tell us whether an update is available.
                if (feed.LoadError is { } warning) throw new IOException(warning);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                problems.Add($"{string.Join(", ", group.Select(i => i.Name).Distinct())}: {ex.Message}");
                continue;
            }

            var releases = new Dictionary<(string, ReleaseChannel), IReadOnlyList<AppVersion>>();
            foreach (var installed in group)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var app = feed.Apps.FirstOrDefault(a => a.App.Id == installed.AppId)?.App
                        ?? throw new InvalidOperationException("This app is no longer listed by its source.");
                    var channel = installed.TrackedChannel!.Value;
                    if (!releases.TryGetValue((app.Id, channel), out var versions))
                        releases[(app.Id, channel)] = versions = await feed.Source.GetVersionsAsync(app, channel, token);
                    var offer = LatestPackages.Newest(installed, versions);
                    if (offer == null)
                    {
                        current++;
                        singleResult = $"{installed.Name} {installed.Version} is already current.";
                        continue;
                    }
                    var (version, package) = offer.Value;
                    if (package.PlatformWarning is { } warning &&
                        !await ConfirmAsync("Package compatibility", $"{app.Name} {version.Version}: {warning}", "Continue"))
                    {
                        skipped++;
                        singleResult = $"Skipped {installed.Name}.";
                        continue;
                    }
                    Status.Text = $"Updating {installed.Name} from {installed.Version} to {version.Version}…";
                    // A change of display name in the catalog must not move an existing installation.
                    var request = new InstallRequest(app with { Name = installed.Name }, version, package, installed.Root)
                        { CatalogKey = feed.Key, TrackLatest = true };
                    var result = await _installer.UpdateAsync(request, feed.Source, token);
                    updated++;
                    singleResult = $"Updated {installed.Name} to {version.Version}.";
                    if (result.MenuWarning is { } warningNote) problems.Add($"{installed.Name}: {warningNote}");
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    problems.Add($"{installed.Name} ({installed.FolderName}, {installed.Root}): {ex.Message}");
                }
            }
        }

        if (installs.Count != 0)
        {
            RefreshCatalogApps();
            ShowCatalogStatus();
            try { await RefreshInstalledAsync(); }
            catch (Exception ex) { problems.Add($"Could not refresh Installed: {ex.Message}"); }
        }
        var summary = single != null ? singleResult :
            installs.Count == 0 ? "No apps installed as latest in your configured locations." :
            $"Updated: {updated}. Already current: {current}." + (skipped > 0 ? $" Skipped: {skipped}." : "");
        Status.Text = string.Join(Environment.NewLine, new[] { summary }.Concat(problems).Where(s => s != null));
    }

}
