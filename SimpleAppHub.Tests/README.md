# Offline integration tests

From the repository root with the .NET 10 SDK:

```shell
dotnet run --project SimpleAppHub.Tests
```

After building the solution in Debug, `dotnet run --project SimpleAppHub.Tests --no-build` reruns the suite. This is a console runner, not a `dotnet test` project; it prints each scenario and exits nonzero on any failure.

The runner references the desktop app and uses Avalonia's headless backend for the window checks. Once packages are restored, all scenarios run offline. They use isolated temporary locations and settings; the HTTP source checks serve fixture bytes through an in-process handler.

- Catalog fields, release order and channels, relative download URLs, exact download bytes, OS-family filtering, and nonblocking architecture/version mismatches.
- Portable installation, side-by-side update, recovery of a missing launch file, discovery in a separate process, and individual version removal.
- Rejection of missing metadata, corrupt ZIPs, and a missing launch target; preservation of the old version and successful retries with corrected packages.
- Preservation of unrelated files, including an unmanaged directory that collides with an install destination.
- Host-native install and uninstall scripts that write markers only in the temporary fixture.
- Bundled catalog search and channel filters, both compatibility dialog choices, install/repair/uninstall via the window, rediscovery after reopening, and saved install locations.
- Single-catalog settings migration, combined results, same-ID source routing, protected sample, duplicate and failed additions, unavailable sources, reload, and removal without uninstalling.
