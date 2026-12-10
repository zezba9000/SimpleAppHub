# Writing a SimpleAppHub plugin

A plugin is a .NET 10 class library. A **plugin ZIP** installs code into the hub; an **app package** is what a source plugin offers to users in Catalog. They are different formats. Plugins run in the hub process as the current user, not in a sandbox.

## Build and try the example

[`examples/GreetingPlugin`](examples/GreetingPlugin/) is a complete offline source with one editable setting and one installable app. From the repository root in PowerShell:

```powershell
dotnet build examples/GreetingPlugin -c Release
$out = 'examples/GreetingPlugin/bin/Release/net10.0'
Compress-Archive -Path "$out/plugin.json","$out/GreetingPlugin.dll" -DestinationPath GreetingPlugin.zip -Force
```

In **Plugins → Browse**, select `GreetingPlugin.zip` and choose **Install plugin**. Select **Greeting guide**, change **Greeting**, and save. Its description in **Catalog** changes immediately. Install **Greeting Guide** and launch it from **Installed** to read the greeting. Restarting the hub retains the plugin and its settings. Removing it removes the source, not the guide already on disk.

## Entry point and package layout

1. Target `net10.0`. Reference [`SimpleAppHub.Plugin`](SimpleAppHub.Plugin/Contracts.cs), not the desktop project. Set `Private="false"` on that project reference: the host supplies the shared contract assembly.
2. Provide a public, concrete class with a public parameterless constructor implementing `IPlugin`. Give it a stable `Id` and a human-readable `Name`. Implement `IAppSourcePlugin` to contribute apps and `IPluginSettings` to contribute a settings page. Neither requires Avalonia.
3. Put `plugin.json` at the **root** of the ZIP (not inside an enclosing folder). For the example:

```json
{
  "id": "example.greeting",
  "name": "Greeting guide",
  "assembly": "GreetingPlugin.dll",
  "type": "GreetingPlugin.GreetingSource"
}
```

`assembly` is a relative path inside the ZIP. `type` is the namespace-qualified type in that DLL. The ID must match the plugin instance's `Id`; use a unique ASCII letters/digits/dot/hyphen/underscore ID such as `yourcompany.source`. `blender`, `coderepos`, and `krita` are reserved. Keep the ID unchanged between releases: settings and installed app ownership use it.

Bundle private managed dependency DLLs next to your entry DLL. Each plugin has its own assembly load context. Don't include the .NET runtime, the hub executable, or a private `SimpleAppHub.Plugin.dll`. Managed assemblies load from the package, not an extracted installation directory. Embed resources in your assembly; don't assume that `Assembly.Location` points at a plugin DLL on disk. A plugin that owns resources can implement `IDisposable`. To replace a plugin with the same ID, remove the old one and install the new ZIP.

## Source lifecycle

- `GetCatalogAsync` returns `AppInfo` records. Keep it fast; defer expensive release discovery until selection. An app ID must remain stable within the source.
- Set the optional `AppInfo.Website` init property to the public HTTP(S) homepage for a **Website** link and favicon in the Catalog row. Use `AppInfo.IconUrl` for a direct image when needed; otherwise the hub finds the site's favicon. `Repository` remains the release source. Installed artwork comes from the installed launcher or its package, independently of these URLs.
- `GetVersionsAsync(app, token)` returns `AppVersion` entries **newest first**. Each has a channel and a set of `AppPackage`s. Offer only the current OS family. Keep available architectures visible and set `PlatformWarning` for mismatches so the user can decide.
- The hub adds **latest** to the picker; do not emit a synthetic version yourself. Give each package variant a stable `AppPackage.UpdateKey` (e.g. `"windows-x64"`), unique within a release. Use the same key on subsequent releases, even when the filename changes, so updates keep the user's selected target. A source offering just one package per release can leave the key unset.
- The desktop calls `GetVersionsAsync(app, channel, token)` when the selected app or channel changes. Its default implementation filters the existing all-channel method, so older plugins do not need to change. Override it to fetch separate feeds on demand. Give beta builds distinct, path-safe version strings: the version also identifies the install directory.
- `OpenPackageAsync(package, token)` returns the selected package's readable stream. The hub owns and disposes that stream. Stream large downloads; do not install files yourself.
- Override `RefreshCatalogAsync` if **Plugins → Reload source** or an explicit app update needs to bypass a cache (the default calls `GetCatalogAsync`). If a successful catalog read served stale data, explain it in `LastCacheWarning`. The hub allows browsing that snapshot but does not apply updates from it. Respect cancellation and propagate failures so the hub can report them.

Ordinary metadata-based ZIPs use a payload-root `metadata.xml`, for example `<metadata><launch>bin/myapp</launch></metadata>`. The host validates paths and handles optional install, repair and uninstall hooks. For an unmodified upstream portable archive, set `AppPackage.PortableLaunchPath` to the exact launcher path relative to the archive root, including any enclosing directory. Use `ArchiveFormat = PortableArchiveFormat.Zip` (default), `TarGz`, or `TarXz`. A package mapped this way **does not execute package hooks**, even when a manifest supplies its launcher. Tar/XZ extraction requires XZ Utils; gzip extraction is built in. A Code Repos catalog can [map upstream filenames to platforms and architectures](README.md#mapping-custom-release-filenames) without writing a new plugin.

Keep enclosing folders in the archive's `PortableLaunchPath`. On install, repair or update, the hub strips single-directory wrappers before placing the payload in its version folder and records the adjusted launch path. It stops at files, sibling entries, or a macOS `.app` bundle. For metadata packages, keep `metadata.xml` and hooks at the payload root; `<launch>` is relative to that root.

For a Linux AppImage, use `PortableArchiveFormat.AppImage` and set `PortableLaunchPath` to the `.AppImage` filename (no directories). Return the upstream file itself from `OpenPackageAsync`; the host saves it as an executable without extracting it or running hooks. The [Krita source](SimpleAppHub.Plugin.Krita/) uses this format on Linux and a portable ZIP on Windows.

The host writes `.simpleapphub-install.json` in each installed version's directory with the concrete `AppVersion.Version`, app and source identity, and relative launch path if one is known. For a `latest` install it also records the tracked channel and package key so future updates can replace that copy in its stable folder. **Installed** reads this record directly, even offline or after the plugin is removed. The row’s **Launch** button uses `InstalledApp.CanLaunch`, which checks whether that copy’s recorded launcher exists on disk. Do not query the installed executable for its version or supply this host-owned file in an archive.

## Optional applications menu entry

`IAppSourcePlugin.MenuPolicy` defaults to `AppMenuPolicy.None`. Existing plugins, including the Greeting example, need no changes: their apps still launch from **Installed**, with no hub-created OS shortcut. To opt in, declare a property on your source class, for example `public AppMenuPolicy MenuPolicy => AppMenuPolicy.InstalledLauncher;`. Pick the policy according to who supplies the target:

- `ManifestOrCatalog` — choose one target for both **Installed → Launch** and the OS menu. Prefer a valid payload-root `metadata.xml` `<launch>`; otherwise use the exact `AppPackage.PortableLaunchPath` from the source. Never scan for a likely executable. If neither source declares a launcher, keep the installation and warn; there is no **Launch** action or menu entry. Code Repos uses this policy. Its existing `packageTargets` launch paths (including Passenger's) work without any catalog or schema update.
- `InstalledLauncher` — the source requests an entry for the validated installed launcher. Blender and Krita use this for upstream archives and AppImages that have no hub metadata.

Absence of a launcher declaration is different from a broken legacy metadata-based package. Required metadata and hook failures still fail the operation and roll back a repair or update. Selecting a manifest launcher for a mapped portable archive never enables hooks.

The host manages a per-user Windows Start Menu shortcut or Linux XDG applications entry for each eligible install. Plugins need not create or remove shortcuts themselves. Each pinned version and each tracked channel in each install root owns its own entry. Repair and tracked updates refresh the entry for that slot; uninstall cleans it up from the installation record even when the source is disabled or removed, without touching other copies' entries.

## Optional settings page

Implement `IPluginSettings` to get a dedicated section when the plugin is selected in **Plugins**. Return one `PluginSetting(Key, Label, DefaultValue, Description)` per text field. Keys must be unique and stable. The host calls `ApplySettings(IReadOnlyDictionary<string,string> values)` before the first catalog read, on restart, and when the user saves. Validate before mutating your configuration; throw a meaningful exception to reject invalid input. After saving, the hub refreshes the source.

Settings are stored per plugin ID in the user's hub settings file as ordinary text, not in a secret store. Removing the plugin preserves those settings for reinstallation. Return an empty list for a page with no options (as Blender does), or omit `IPluginSettings` to show no settings page at all.

For custom controls or source-specific actions, implement `IPluginSettingsPage<Control>` (or a subtype such as `UserControl`) instead. Reference the host's Avalonia version, currently `12.2.1`, and leave Avalonia DLLs out of your ZIP. `CreateSettingsPage(IDictionary<string,string> draft)` runs on the UI thread when the page opens. Return a new control and write edits to the supplied draft, using the same stable keys declared by `Settings`. The host's **Save settings** button calls `ApplySettings` and persists the edited values; switching plugins discards unsaved edits. UI-free plugins only need the base contracts.
