using System.IO.Compression;
using System.Text.Json;

namespace SimpleAppHub.Tests;

// Two ordinary local catalogs deliberately offer the same app ID from different sources.
internal static class DesktopCatalogFixture
{
    public static string WriteFilesOnly(string temp)
    {
        string directory = Directory.CreateDirectory(Path.Combine(temp, "first")).FullName;
        string[] packages = ["winX-x64.zip", "winX-arm64.zip", "linuxX-x64.zip", "linuxX-arm64.zip", "macosX-x64.zip", "macosX-arm64.zip"];
        byte[] zip = HubFixture.Zip(("readme.txt", "first"));
        foreach (var asset in packages) File.WriteAllBytes(Path.Combine(directory, asset), zip);
        return WriteCatalog(directory, "first", new { version = "1.0", channel = "Release", packages });
    }

    public static string WriteMapped(string temp)
    {
        string directory = Directory.CreateDirectory(Path.Combine(temp, "second")).FullName;
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "macos";
        const string asset = "SharedApp-portable.zip";
        string launch = OperatingSystem.IsWindows() ? "app/launch.cmd" : "app/launch.sh";
        using (var zip = ZipFile.Open(Path.Combine(directory, asset), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry(launch);
            entry.ExternalAttributes = unchecked((int)0x81ed0000); // Regular file, 0755.
            using var script = new StreamWriter(entry.Open());
            script.Write((OperatingSystem.IsWindows() ? "@echo off\r\n" : "#!/bin/sh\n") + "mkdir launched-second\n");
        }
        return WriteCatalog(directory, "second", new { version = "1.0", channel = "Release", packages = Array.Empty<string>(),
            packageTargets = new Dictionary<string, object> { [os] = new { x64 = new { url = asset, launch } } } });
    }

    private static string WriteCatalog(string directory, string publisher, object release)
    {
        string path = Path.Combine(directory, "catalog.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            apps = new[] { new { id = "shared.id", name = "Shared App", publisher, category = "Examples",
                description = "", repository = "https://github.com/example/app", versions = new[] { release } } }
        }));
        return path;
    }
}
