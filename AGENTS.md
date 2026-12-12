# SimpleAppHub — Agent Instructions

## Project Overview

SimpleAppHub is a C# .NET 10 AvaloniaUI application that functions as a lightweight app/game store. It uses a plugin-based architecture for app sources and management.

## Solution Structure

```
SimpleAppHub.slnx
├── SimpleAppHub.Plugin/              # Shared contracts and models (no UI dependency)
├── SimpleAppHub/                     # Avalonia desktop app, installer, settings, bundled sample
├── SimpleAppHub.Plugin.CodeRepos/    # First-party JSON catalog source
├── SimpleAppHub.Plugin.Blender/      # Official portable Blender builds
├── SimpleAppHub.Plugin.Krita/        # Official Krita portable ZIPs and AppImages
├── examples/GreetingPlugin/          # Buildable third-party source with settings
└── SimpleAppHub.Tests/               # Offline package lifecycle checks
```

All plugins **must** reference `SimpleAppHub.Plugin` and implement its interfaces. The main app references the plugin library for shared types.

## Starting point

Check out [SimpleUpdate](https://github.com/zezba9000/SimpleUpdate) beside this repository for the built-in hub updater. From the repository root, build with `dotnet build SimpleAppHub.slnx` and run with `dotnet run --project SimpleAppHub`. For a store-managed build or a checkout without SimpleUpdate, pass `-p:EnableBuiltInUpdates=false`.
Run the offline integration checks with `dotnet run --project SimpleAppHub.Tests`.

To try the catalog-to-install flow without a server, use a Debug build:

1. In **Settings**, add a writable install location (a temporary folder works).
2. In **Catalog**, select **Welcome Guide** and install the default **latest** option to track the selected channel, or choose a concrete version to pin it.
3. In **Installed**, launch the guide. Close and reopen the hub: the version should still be listed.
4. Repair the version from **Catalog**, or uninstall it from **Installed**. Other version folders should remain untouched.

The public catalog is an `apps` list of repository pointers with optional display metadata and asset rules. `SimpleAppHub/Sample/catalog.json` illustrates the explicit offline alternative: `versions` in newest-first order with package paths relative to the catalog. Debug builds generate its ZIPs from `SimpleAppHub/Sample/WelcomeGuide/`.

The hub starts with [**SimpleAppHub Catalogs**](https://raw.githubusercontent.com/zezba9000/SimpleAppHub.Catalogs/main/catalog.json), labeled **(default)**. Debug builds also ship the protected **Bundled sample**. Release builds omit its Settings entry and payload, and filter `simpleapphub.welcome` and `simpleapphub.testapp` out of JSON catalog results without changing the catalog or installed library. The remote is added once when upgrading older settings, without replacing custom feeds or install locations. If it is slow or offline, installed apps and Settings remain usable. Blender, Krita, and installed source plugins contribute additional Catalog results without adding URLs to these settings.

In **Settings → Catalog sources**, add a JSON catalog by HTTP(S) URL or absolute file path. Select a source to reload it, change its address with **Save address**, or remove it. Only the sample is protected. Editing or removing the default persists across restarts and leaves installed apps on disk. The Catalog tab searches all loaded sources together; each result names its source.

Code Repos fetches published release assets from GitHub or GitLab when versions are requested, not when listing catalog apps. Explicit `versions` opt an app out of discovery. The desktop installer owns version directories. The library is discovered from disk, independently of whether a catalog or release host is online.

Package scripts run as the current user, in the installed version directory. Use catalogs whose publishers you trust. A failed repair restores the previous version directory; the hub cannot undo changes a script made elsewhere.

## Core concepts and design targets

### Plugin System
- Plugins implement `IPlugin` (and typically `IAppSourcePlugin`).
- **Plugins** installs and removes local managed plugin ZIPs; optional `IPluginSettings` pages have per-plugin persistence. Keep [PluginDocs.md](PluginDocs.md) and its buildable example up to date with contract changes.
- Built-in plugins remain listed and can only be disabled or re-enabled. Preserve configured feeds and installed apps when a source is disabled.
- Keep ordinary catalog ZIP metadata and script behavior intact. Source plugins may instead specify a relative launch path for unmodified portable archives: these must not run hooks.
- `IAppSourcePlugin.MenuPolicy` defaults to `AppMenuPolicy.None`. Code Repos uses `ManifestOrCatalog`: prefer a valid payload `metadata.xml` `<launch>` for **both** in-app Launch and the menu, otherwise use the exact catalog-declared portable launch path. Never guess a target. Blender and Krita use `InstalledLauncher`; third-party sources can opt into either policy.

### App Management
- Multiple versions of an app can be installed side-by-side.
- Release channels: `Release | Beta | Alpha | Testing`.
- Operations: Install, Uninstall, Update, Repair.
- **Installed → Update** and **Update All Apps** refresh tracked installs from their original source, channel and package target. The bulk action covers all configured roots and leaves pinned installs alone.
- The installer owns eligible per-user Windows Start Menu or Linux XDG applications entries per install root and slot (pinned version or tracked channel). Refresh that slot on repair/update; on uninstall remove only its owned entry, even with its source disabled or removed. **Installed → Launch** does not depend on a menu entry.

### Install Locations
- Default app install root on a new setup: `/Applications/SimpleAppHub` on macOS, `~/SimpleAppHub` on Linux, `C:\SimpleAppHub` (system drive) on Windows. Keep saved install locations on upgrade.
- Pinned apps use `<Root>\<AppName>\<Version>\`; tracked apps use `latest` (Release) or `latest-<channel>` instead of the version folder. The install marker records the actual version.
- Settings allow adding/removing alternative install locations.
- An install request carries its own root. Persisting a root preference per app is a later milestone.

### Package Format (CodeRepos)
- Standard releases are `.zip` files. For custom names an app can add `packageTargets` keyed by platform and architecture, e.g. `win` → `x64` → `{ "asset": "upstream-{version}.zip", "launch": "bin/app.exe" }`. Match actual published assets, never synthesize download URLs. Offline catalogs still support per-version `url` mappings. Mapped Linux `.tar.gz` archives are always hook-free; see [the catalog schema example](README.md#mapping-custom-release-filenames).
- Platform naming:
  - Specific: `win11-x64.zip`, `win11-x86.zip`, `linux-x64.zip`, etc.
  - Generic (any OS version): `winX-x64.zip`, `linuxX-x64.zip`, etc.
- Offer only packages for the current OS family. Within that family, keep all published architectures visible; warn on a mismatched architecture or OS version and allow the user to proceed or cancel.
- With neither a manifest launcher declaration nor a catalog launch path, keep the installation, warn, disable **Launch**, and omit its menu entry. Do not mask broken required metadata or hook failures in legacy metadata-based packages; preserve their validation and rollback.
- Place `metadata.xml` at the payload root; for example, `<metadata><launch>bin/app.exe</launch></metadata>`. The installer strips single-directory wrappers but preserves sibling entries and macOS `.app` bundles. A source's explicit portable launch path is relative to the **archive**; the installed marker's path is relative to the **version folder**.
- Optional scripts inside the extracted folder:
  - `install.bat` / `install.sh`
  - `uninstall.bat` / `uninstall.sh`
  - Others as needed (repair, etc.)
- A mapped portable archive never runs hooks, even when its manifest supplies the preferred launcher. Passenger's existing catalog launch path supplies its Windows or Linux shortcut without a catalog update.

## Key Interfaces & Models

Located in `SimpleAppHub.Plugin`:

- `IPlugin`
- `IAppSourcePlugin` — catalog fetching, version listing, package download
- `IAppInstaller` — install/uninstall/update/repair
- `AppInfo`, `AppVersion`, `InstallRequest`, `ReleaseChannel`

## UI Guidelines

- Clean and straightforward Avalonia UI.
- Minor color fades or subtle images are acceptable; avoid visual clutter.
- Layout:
  - **Left panel**: Categories + search box at the top
  - **Right panel**: App list results

## CodeRepos Plugin Specifics

- Consumes a JSON catalog URL that lists apps with:
  - Name, publisher, category, description
  - GitHub or GitLab repository source
  - Optional `website` for the Catalog row's homepage link and favicon. Installed rows use local launcher artwork even when the source is disabled.
- Parses release assets matching the expected zip naming convention.
- Responsible for platform detection and mismatch warnings.

## Conventions for Agents

- Prefer the shared types in `SimpleAppHub.Plugin` rather than duplicating models.
- Keep install/uninstall logic centralized in the main app’s installer service; plugins should focus on discovery and download.
- When adding new plugins, follow the existing `CodeRepos` structure.
- Settings (install paths, etc.) should be persisted and respected by the installer.
- Always handle the portable vs scripted install distinction.
- Platform mismatch must be a non-blocking warning.

## Build & Target

- Target framework: `net10.0`
- Avalonia UI (Fluent theme)
- Implicit usings and nullable enabled
- Use `publish_to_github.bat` or `sh publish_to_github.sh` for updater-ready hub release ZIPs. These are separate from CodeRepos catalog packages; see the [publishing instructions](README.md#publishing-a-github-release).

## Next implementation milestones

- [x] Discover release versions and assets directly from GitHub/GitLab; keep the explicit catalog usable for offline fixtures.
- [ ] Add a plugin marketplace for discovering published plugins; local ZIP installation is available.
- [ ] Add per-app install-location overrides to settings and the UI.
- [ ] Revisit a persistent installed-app database if scanning configured locations stops being sufficient.
