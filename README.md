# SimpleAppHub

SimpleAppHub is an Avalonia desktop app for browsing catalogs and installing, launching, repairing, and uninstalling versioned apps.

## Try the public catalog

1. With the .NET 10 SDK installed, run `dotnet run --project SimpleAppHub` from the repository root.
2. Select **SimpleAppHub.TestApp** in **Catalog**, choose the matching package, and click **Install version**. You can choose a writable install location in **Settings** first.
3. Open **Installed → Launch**. The test app should display “SimpleAppHub Test App.” Use **Uninstall version** to remove it.

The [default catalog](https://raw.githubusercontent.com/zezba9000/SimpleAppHub.Catalogs/main/catalog.json) lists ZIPs from [TestApp releases](https://github.com/zezba9000/SimpleAppHub.TestApp/releases). You can remove this feed in **Settings → Catalog sources**. Choose **Restore default catalog** there to add it back without typing the URL. Only the bundled offline Welcome Guide catalog is protected.

Run `dotnet run --project SimpleAppHub.Tests` for the offline integration suite. To check the actual published TestApp against a temporary install location, run `dotnet run --project SimpleAppHub.Tests -- --verify-published`.
