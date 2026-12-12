# SimpleAppHub

SimpleAppHub is an Avalonia desktop app for browsing catalogs and installing, launching, repairing, and uninstalling versioned apps.

## Try the public catalog

1. Install the .NET 10 SDK and check out [SimpleUpdate](https://github.com/zezba9000/SimpleUpdate) beside this repository (`../SimpleUpdate`). Run `dotnet run --project SimpleAppHub` from the hub repository root. To run without that checkout, add `-p:EnableBuiltInUpdates=false`.
2. Select **Passenger IDE** in **Catalog**, choose the matching package, and click **Install version**. You can choose a writable install location in **Settings** first.
3. Open **Installed** and click **Launch** on Passenger’s row. Use **Uninstall** on that row to remove that copy.

The [default catalog](https://raw.githubusercontent.com/zezba9000/SimpleAppHub.Catalogs/main/catalog.json) includes [Passenger IDE](https://github.com/Zaneris/passenger/releases) and [Godot](https://github.com/godotengine/godot-builds/releases). You can remove this feed in **Settings → Catalog sources** and choose **Restore default catalog** to add it back.

Debug builds also include the protected offline **Welcome Guide** catalog and show [SimpleAppHub.TestApp](https://github.com/zezba9000/SimpleAppHub.TestApp/releases) from the default catalog. Release builds omit the bundled catalog and its packages, and ignore the two internal app IDs when reading JSON catalogs. The public catalog and previously installed copies are unchanged.

Catalog rows with a project homepage show a **Website** link and load the site's icon in the background. **Installed** looks for artwork in that installed copy instead: an embedded Windows EXE icon, a macOS bundle icon, or a Linux icon associated with the launcher. No website or running app is needed. When no icon is available, the row shows a generic app symbol.

URL catalogs are cached between launches. The hub uses the server's freshness lifetime (`Cache-Control: max-age` or `Expires`), or five minutes when no lifetime is supplied. Once the copy expires, the hub uses `ETag` or `Last-Modified` when available: an unchanged catalog needs only a `304 Not Modified` response. Without either validator, checking requires downloading the JSON again. **Reload selected** checks immediately, even when the copy is fresh.

The hub honors `no-store` and `no-cache`. If a server is temporarily unavailable and its policy permits using an older copy, the hub shows the cached catalog with a notice. This cache is for catalog JSON only, not package ZIPs or local catalog files.

Run `dotnet run --project SimpleAppHub.Tests` for the offline integration suite. To check the actual published TestApp against a temporary install location, run `dotnet run --project SimpleAppHub.Tests -- --verify-published`.

## Installing and updating apps

On macOS, new setups install managed apps in `/Applications/SimpleAppHub` (for example, `/Applications/SimpleAppHub/Passenger IDE/latest/`). On Linux, the default is `~/SimpleAppHub`. Existing setups keep their saved locations. To use the new default for future installs, add its absolute path in **Settings** and keep the old location listed. If your account cannot write to `/Applications`, choose a writable install location in **Settings**.

The version picker defaults to **latest** for the selected channel. Choose it to track new releases, or choose a numbered version to pin it. Both can be installed side by side, even when they currently contain the same version. Existing installs remain pinned.

The **Installed** tab shows the actual installed version. Click **Update** next to a `latest` install to update just that copy, or **Update All Apps** at the bottom right to check all tracked copies across your configured install locations. Both buttons refresh the original source and keep the selected channel and package target. Pinned versions are left alone. If a source is unavailable or a package fails to install, the previous copy stays in place and the other apps are still checked.

Tracked releases live in `<root>/<app>/latest/`; other channels use `latest-beta/`, `latest-alpha/` or `latest-testing/`. The installer strips enclosing directories that contain only another directory. For example, `blender-5.3/app/blender.exe` becomes `Blender/latest/blender.exe`, so a shortcut to that file still works when the next archive changes the wrapper name. Files alongside folders, sibling directories such as `bin` and `lib`, and macOS `.app` bundles keep their layout.

Existing installs keep working in place. To adopt the shorter path now, select the installed copy in **Catalog** and choose **Repair version**; otherwise the next version update adopts it. If you made your own shortcut into an old wrapper, repoint it once. To remove just one copy, use **Uninstall** on its **Installed** row or from its selected version in **Catalog**.

### Launching from the applications menu

On Windows, eligible installs get a shortcut in your per-user Start Menu. On Linux, they get a `.desktop` entry in the XDG applications directory (`$XDG_DATA_HOME/applications`, normally `~/.local/share/applications`). **Installed → Launch** requires a known launcher that exists on disk. The hub does not guess which executable to run.

- **Code Repos** uses the same target for **Installed → Launch** and the menu. It prefers a valid `<launch>` in the payload's `metadata.xml`, then uses the exact portable `launch` path declared by the catalog. Passenger IDE already declares that path, so it gets a Windows `.lnk` or Linux `.desktop` entry without a catalog update. If neither source declares a launcher, the package stays installed with a warning, **Launch** is unavailable, and no shortcut is created.
- **Blender** and **Krita** use the installed launch target, so their unmodified upstream packages get entries without a hub-specific manifest. Other source plugins get no entries unless they [opt in](PluginDocs.md#optional-applications-menu-entry).

Pinned versions and tracked channels get separate entries, as do copies in different install locations. When you open the hub, it also registers eligible older installs whose source is still configured and enabled; no download is needed. Repair refreshes the selected copy's entry; updating a tracked channel refreshes that same entry rather than adding one for every release. Disabling a source leaves its installs and shortcuts in place. Uninstall removes only that copy's hub-owned entry, even if its source is disabled or no longer installed.

## Mapping custom release filenames

Code Repos catalogs are repository pointers. A minimal live catalog is `{"apps":[{"repository":"https://github.com/owner/project"}]}`. Public `gitlab.com` projects, including subgroups, work too. You can set a stable `id` and add `name`, `publisher`, `category` and `description` for display. Keep the same ID when migrating an existing catalog so tracked installs can still update.

Set the optional `website` field to the app's public HTTP(S) homepage (for example, `"website": "https://passenger-ide.net/"`). It is separate from `repository`, which still supplies releases. If the homepage has no usable favicon, `iconUrl` can point directly to a public PNG or ICO. Both fields are optional for repository pointers and explicit catalogs.

Published release assets named `win11-x64.zip`, `linuxX-arm64.zip`, etc. work without any mapping. For other names, set `packageTargets` **once on the app**, not once per release. Both `asset` and `launch` can use `{tag}` (the original tag) and `{version}` (the tag without a leading `v` or `V` before a digit). The expanded `asset` must match an uploaded filename exactly. For example:

```json
{
  "repository": "https://gitlab.com/example/tools/editor",
  "packageTargets": {
    "win": { "x64": { "asset": "Editor-{version}-portable.zip", "launch": "Editor/Editor-{tag}.exe" } },
    "mac": { "arm64": { "asset": "Editor-macos-arm64.zip", "launch": "Editor.app/Contents/MacOS/Editor" } },
    "lin": { "arm": { "asset": "Editor-{tag}-armhf.tar.gz", "launch": "Editor/editor" } }
  }
}
```

Selecting the app queries the host’s releases API for up to **20 recent published releases**, across all channels. The picker shows matching releases newest first; a channel can be empty if it has no build for the current OS in that window. Other architectures on the same OS remain available with a warning. Drafts, upcoming releases, generated source archives and tags that cannot be used as version folder names are skipped. Tag labels such as `alpha`, `beta`, `rc` and `nightly` select the corresponding channel; otherwise a GitHub prerelease goes to **Beta**. GitLab projects must publish release asset links, not just Git tags or CI artifacts.

If filenames change between releases, an optional app-level `packageTargetFallbacks` array accepts additional maps in the same format as `packageTargets`. For each architecture the hub uses the first matching rule, checking `packageTargets` first. For example, Godot can prefer architecture-specific macOS ZIPs and fall back to a universal ZIP when that is all a release provides.

If GitHub rate-limits the API, Code Repos reads the repository’s public Releases pages and their published asset links instead. This works on first use, without a token or a previously cached list. Channel switches can reuse a recent result for up to five minutes. **Reload selected**, individual **Update** and **Update All Apps** check again even when the pointer catalog hasn’t changed. If discovery fails, the hub reports the error instead of treating a partially loaded list as current.

`launch` is relative to the archive root, including any wrapper. For tag `v2.0`, the Windows example selects `Editor-2.0-portable.zip` and launches `Editor/Editor-v2.0.exe` from its payload. If expansion produces a reserved or otherwise unsafe path component, that target is not offered for the release. A valid payload manifest takes precedence. ZIPs with a portable launch path and mapped Linux `.tar.gz` packages never run hooks. Standard metadata-based ZIPs retain their validation and hook behavior.

**Offline or fixed catalogs** can still include `versions`. Its presence, even `[]`, opts that app out of host discovery. Each version can use `packages` with absolute HTTP(S) URLs or paths relative to the catalog, and per-version `packageTargets` with `url` instead of `asset`. Per-version `launch` paths are literal; placeholders are not expanded. See the [bundled offline catalog](SimpleAppHub/Sample/catalog.json).

## Built-in app sources

Select **Blender** in **Catalog**. **Release** lists stable builds from the six newest series in [Blender's release archive](https://download.blender.org/release/). Choose **Beta** for portable builds marked beta in Blender's [daily builds](https://builder.blender.org/download/daily/) and [daily archive](https://builder.blender.org/download/daily/archive/). Betas have distinct build IDs and install alongside stable versions; alpha builds and release candidates are excluded. Windows uses `.zip` builds; Linux uses `.tar.xz` and needs XZ Utils (`xz`). MSI/MSIX installers and macOS disk images are not offered.

Select **Krita** in **Catalog** for portable digital painting builds from KDE. **Release** lists [current releases](https://download.kde.org/stable/krita/) and selected older versions from the [KDE archive](https://download.kde.org/Attic/krita/); **Beta** lists [published betas](https://download.kde.org/unstable/krita/). Windows gets the application ZIP, not the setup EXE or debug symbols. Linux gets the standalone AppImage. Each version installs in its own folder and is tracked from the hub’s install record. There is no macOS package in this source.

In **Plugins**, the built-in **Blender**, **Krita**, and **Code Repos** plugins can be disabled or re-enabled, never removed. Disabling Code Repos pauses the bundled sample and your JSON catalogs without deleting any addresses. These choices persist across restarts. Plugins installed from trusted local ZIPs still offer **Remove plugin**. In either case, already-installed apps remain available in **Installed**.

See [Writing a SimpleAppHub plugin](PluginDocs.md) for the plugin manifest, optional settings API, and a working third-party example. The desktop host is published without .NET trimming so APIs used only by plugins remain available.

## Updating SimpleAppHub itself

The window title shows the running version. Portable builds check [SimpleAppHub releases](https://github.com/zezba9000/SimpleAppHub/releases) at startup without interrupting catalog browsing. Use **Check for updates** at the bottom left to check manually. A newer stable release is installed only after you choose **Install and restart**. This is separate from **Update All Apps**, which updates apps installed as `latest`, not the hub itself.

If GitHub rate-limits the API, the portable updater checks the public latest release instead. It still requires the correct platform ZIP, exact byte length and GitHub-published SHA-256 digest.

For in-place updates, extract an entire `SimpleAppHub-<rid>.zip` into a writable directory and launch the executable there. On Linux, use a folder in your home directory such as `~/Applications/SimpleAppHub` for the hub itself, separate from the apps it manages. Development builds and plain `dotnet publish` output do not have the ownership manifest required for an in-place update.

### Publish flag: `EnableBuiltInUpdates`

Pass `-p:EnableBuiltInUpdates=false` to `dotnet publish` for a store-managed build (e.g. Flathub):

```sh
dotnet publish SimpleAppHub -c Release -r linux-x64 --self-contained true -p:EnableBuiltInUpdates=false -o artifacts/store/linux-x64
```

- `false` — **Notify only.** At startup the hub checks GitHub for a newer stable SimpleAppHub release. If one exists, a notice shows the version and directs the user to their store or package manager. The hub never downloads or installs its own update or restarts itself. No SimpleUpdate checkout is required.
- `true` (default when omitted) — **Built-in updater.** The hub checks at startup and offers **Install and restart** for portable releases. This requires the sibling SimpleUpdate checkout.

The flag affects SimpleAppHub itself, not the apps installed from its catalogs.

## Publishing a GitHub release

With the sibling SimpleUpdate checkout, Python 3 and the .NET SDK, test a real release ZIP locally:

```powershell
.\publish_to_github.bat 1.0.0 --package-only win-x64
```

On Unix use `sh publish_to_github.sh` with the same arguments. The script stamps the project version, updater configuration and Windows manifest. A single-target ZIP goes to `artifacts/publish/releases/v<version>/<rid>/`. Omit the RID to package all seven supported targets (Windows x64/x86/Arm64, Linux x64/Arm64, macOS x64/Arm64).

To publish, commit and push the intended source and version first, then run `.\publish_to_github.bat <version>` with the GitHub CLI authenticated for this repository. It builds the full set, uploads to a draft, verifies asset sizes and SHA-256 digests, then marks the release public and latest. Use `<version> --upload-only` to retry from the completed `all/` directory. The script does not commit or push source changes.
