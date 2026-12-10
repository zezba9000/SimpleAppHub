using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Plugin.CodeRepos;

internal enum PackageAvailability { Unrecognized, ForeignOS, HostOS }

internal static partial class PackageTarget
{
    [GeneratedRegex(@"\A(?<os>win|windows|linux|macos|mac|osx)(?<version>x|[0-9]+(?:\.[0-9]+){0,3})?-(?<arch>[a-z][a-z0-9]*)\.zip\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssetName();

    internal static PackageAvailability Classify(string fileName, out string? warning)
    {
        warning = null;
        var match = AssetName().Match(fileName);
        if (!match.Success || !Enum.TryParse<Architecture>(match.Groups["arch"].Value, true, out var arch))
            return PackageAvailability.Unrecognized;

        var os = match.Groups["os"].Value.ToLowerInvariant() switch
        {
            "win" or "windows" => "Windows",
            "mac" or "macos" or "osx" => "macOS",
            _ => "Linux"
        };
        var hostOS = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" :
            OperatingSystem.IsMacOS() ? "macOS" : null;
        var hostVersion = Environment.OSVersion.Version;
        // Windows 11 still identifies itself as NT 10.0; build 22000 starts the Windows 11 line.
        var major = OperatingSystem.IsWindows() && hostVersion.Major == 10 && hostVersion.Build >= 22000
            ? 11 : hostVersion.Major;
        var version = match.Groups["version"].Value;
        var specific = version.Length > 0 && !version.Equals("x", StringComparison.OrdinalIgnoreCase);
        var versionMatches = true;
        if (specific)
        {
            int[] hostParts = [major, hostVersion.Minor, hostVersion.Build, hostVersion.Revision];
            var parts = version.Split('.');
            for (var i = 0; i < parts.Length; ++i)
            {
                if (!int.TryParse(parts[i], out var part))
                    return PackageAvailability.Unrecognized;
                versionMatches &= part == hostParts[i];
            }
        }

        if (os != hostOS)
            return PackageAvailability.ForeignOS;

        var hostArch = RuntimeInformation.OSArchitecture;
        if (arch != hostArch || !versionMatches)
        {
            var target = specific ? $"{os} {version}" : os;
            warning = $"Package targets {target} {arch}; this system is {hostOS} {major}.{hostVersion.Minor}" +
                $" (OS version {hostVersion}, {hostArch}).";
        }
        return PackageAvailability.HostOS;
    }
}
