# Offline integration tests

From the repository root with the .NET 10 SDK:

```shell
dotnet run --project SimpleAppHub.Tests
```

After building the solution in Debug, `dotnet run --project SimpleAppHub.Tests --no-build` reruns the suite. This is a console runner, not a `dotnet test` project; it prints each scenario and exits nonzero on any failure.

The default build uses a sibling [SimpleUpdate](https://github.com/zezba9000/SimpleUpdate) checkout. The desktop scenario checks the window version and drives an offline update offer through dismissal, confirmation and a failed install. Run `dotnet run --project SimpleAppHub.Tests -p:EnableBuiltInUpdates=false` to test the store build: a newer stable release shows a notice without an install control or SimpleUpdate dependency. The checks use fixture release metadata, not GitHub.

The runner references the desktop app and uses Avalonia's headless backend for the window checks. Once packages are restored, all scenarios run offline. They use isolated temporary locations and settings; the HTTP source checks serve fixture bytes through an in-process handler.

- Catalog fields, release order and channels, relative download URLs, exact download bytes, OS-family filtering, and nonblocking architecture/version mismatches.
- Optional website metadata, favicon links and ICO fallback, direct artwork URLs, recycled catalog rows, and installed launcher icons available offline.
- Lazy GitHub/GitLab pointer discovery, paginated releases, actual published asset names and URLs, cancellation/failure recovery, and a tracked update after an upstream release changes without a catalog edit.
- Explicit OS/architecture mappings for nonstandard filenames alongside legacy `packages`, portable launch targets, and Linux tar/gzip packages.
- Blender's stable archive and beta build feeds, channel filtering, exclusion of installers, and portable archive installation.
- Krita's KDE listings, portable Windows ZIP and Linux AppImage selection, and the single-file AppImage lifecycle.
- Built-in plugins cannot be removed. Disabling them persists across restarts without losing JSON catalogs, settings or installed apps.
- Installing a third-party plugin ZIP, editing the example's settings, loading it across restarts, routing a catalog install through it, and keeping installed apps after its removal.
- Private HTTP catalog caching across restarts: fresh reads without a request, conditional reloads, changed content, cache directives, and offline/error recovery.
- Portable installation, side-by-side update, recovery of a missing launch file, discovery in a separate process, and individual version removal.
- Stable shortcut paths across releases with different archive wrappers; repair of an older nested installation; preservation of sibling directories and macOS bundles.
- Rollback for broken required metadata, corrupt ZIPs, and failed package hooks; preservation of the old version and successful retries with corrected packages.
- Preservation of unrelated files, including an unmanaged directory that collides with an install destination.
- Host-native install and uninstall scripts that write markers only in the temporary fixture.
- Bundled catalog search and channel filters, both compatibility dialog choices, install/repair/uninstall via the window, rediscovery after reopening, and saved install locations.
- First-run remote seeding, upgrades from single- and multi-catalog settings (including empty or duplicate feeds), preservation of install locations and source order, and saved removal across restart.
- The default remote uses a controlled in-process HTTP handler in the window tests: a pending request, an HTTP failure, a successful response and a late response after removal exercise real UI behavior without contacting GitHub.
- Combined results, same-ID source routing, protected sample, editing the default address, duplicate and failed additions, unavailable sources, reload, and removal without uninstalling.

Run `python3 -B tools/test_publish_to_github.py` (`py -3 -B tools/test_publish_to_github.py` on Windows) from the repository root to test the release launchers, draft upload, digest verification and retry without contacting GitHub.

## Check the published catalog

`dotnet run --project SimpleAppHub.Tests -- --verify-published` is a separate, online check. It fetches the default catalog without credentials, installs the native TestApp release in a temporary location, verifies discovery and uninstalls it. On Windows it also opens and closes the installed test window. Run it on a listed OS/architecture after publishing a release or changing a download URL.

On a supported Windows or Linux host, `dotnet run --project SimpleAppHub.Tests -- --verify-blender` downloads the current native portable Blender release (hundreds of MB), installs it in a temporary folder, verifies the version and launch path from the hub's on-disk install record, then uninstalls it. Append `beta` to exercise the newest available native beta instead. Neither check launches Blender. Linux requires XZ Utils for extraction.

Use `dotnet run --project SimpleAppHub.Tests -- --verify-krita` (or `--verify-krita beta`) for the same check against KDE's real Krita packages. It does not launch Krita or run an installer.

`dotnet run --project SimpleAppHub.Tests -- --verify-passenger` uses the public Code Repos catalog to install, rediscover, and remove the native Passenger IDE portable build without running it. To verify a catalog edit before publishing, append its absolute JSON file path.
