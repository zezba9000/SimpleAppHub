# SimpleAppHub — Agent Instructions

## Project Overview

SimpleAppHub is a C# .NET 10 AvaloniaUI application that functions as a lightweight app/game store. It uses a plugin-based architecture for app sources and management.

## Solution Structure

```
SimpleAppHub.sln
├── src/SimpleAppHub.Plugin/              # Shared contracts, models, interfaces
├── src/SimpleAppHub/                     # Main Avalonia desktop app
└── src/SimpleAppHub.Plugin.CodeRepos/    # First-party GitHub/GitLab source plugin
```

All plugins **must** reference `SimpleAppHub.Plugin` and implement its interfaces. The main app references the plugin library for shared types.

## Core Concepts

### Plugin System
- Plugins implement `IPlugin` (and typically `IAppSourcePlugin`).
- Third-party plugins are supported via a plugin installer. Plugins themselves can be listed and installed from the hub.
- Dynamic loading is preferred for third-party plugins.

### App Management
- Multiple versions of an app can be installed side-by-side.
- Release channels: `Release | Beta | Alpha | Testing`.
- Operations: Install, Uninstall, Update, Repair.
- Users can install the latest version or a specific version.

### Install Locations
- Default root: `C:\SimpleAppHub` (or equivalent drive letter).
- Apps are stored as: `<Root>\<AppName>\<Version>\`
- Settings allow adding/removing alternative install locations.
- Individual apps may override the default location.

### Package Format (CodeRepos)
- Releases are `.zip` files.
- Platform naming:
  - Specific: `win11-x64.zip`, `win11-x86.zip`, `linux-x64.zip`, etc.
  - Generic (any OS version): `winX-x64.zip`, `linuxX-x64.zip`, etc.
- If a platform-specific package does not match the current system, warn the user but allow them to proceed or cancel.
- Every zip **must** contain a `metadata.xml` defining:
  - Launch file/script
  - Optional description and other metadata
- Optional scripts inside the extracted folder:
  - `install.bat` / `install.sh`
  - `uninstall.bat` / `uninstall.sh`
  - Others as needed (repair, etc.)
- If no install script is present, the app is treated as portable. A Start Menu alias is created automatically when `metadata.xml` exists.
- If no uninstall script is present, uninstall simply removes the version folder and any aliases.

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

## Out of Scope / Future Work

- Full implementation of GitHub/GitLab release parsing
- Persistent installed-app database
- Plugin marketplace UI
- Start Menu / desktop shortcut creation details
- Per-app install location override UI
