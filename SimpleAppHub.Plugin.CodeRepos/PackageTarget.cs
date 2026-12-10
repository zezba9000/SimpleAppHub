using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SimpleAppHub.Plugin.CodeRepos;

internal sealed record PackageHost(string? OS, Architecture Architecture, Version Version)
{
    internal static PackageHost Current { get; } = new(
        OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : null,
        RuntimeInformation.OSArchitecture, Environment.OSVersion.Version);

    // Windows 11 still identifies itself as NT 10.0; build 22000 starts the Windows 11 line.
    internal int Major => OS == "Windows" && Version.Major == 10 && Version.Build >= 22000 ? 11 : Version.Major;
}

internal sealed partial record PackageTarget(string OS, Architecture Architecture)
{
    private string? VersionText { get; init; }
    private int[] VersionParts { get; init; } = [];

    // Both catalog syntaxes identify the same target. Keep the OS version's precision
    // (11 and 11.0 have different matching rules), but not aliases or leading zeroes.
    internal string UpdateKey(PortableArchiveFormat format) =>
        $"{OS.ToLowerInvariant()}{string.Join('.', VersionParts)}-{Architecture.ToString().ToLowerInvariant()}-{format.ToString().ToLowerInvariant()}";

    [GeneratedRegex(@"\A(?<os>win|windows|linux|macos|mac|osx)(?<version>x|[0-9]+(?:\.[0-9]+){0,3})?-(?<arch>[a-z][a-z0-9]*)\.zip\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssetName();

    internal static string? NormalizeOS(string key) => key.ToLowerInvariant() switch
    {
        "win" or "windows" => "Windows",
        "mac" or "macos" or "osx" => "macOS",
        "lin" or "linux" => "Linux",
        _ => null
    };

    internal static Architecture? MappedArchitecture(string key) => key.ToLowerInvariant() switch
    {
        "x86" => Architecture.X86,
        "x64" => Architecture.X64,
        "arm" => Architecture.Arm,
        "arm64" => Architecture.Arm64,
        _ => null
    };

    internal static PackageTarget? FromAssetName(string fileName)
    {
        var match = AssetName().Match(fileName);
        if (!match.Success || !Enum.TryParse<Architecture>(match.Groups["arch"].Value, true, out var arch))
            return null;
        var target = new PackageTarget(NormalizeOS(match.Groups["os"].Value)!, arch);
        var version = match.Groups["version"].Value;
        if (version.Length == 0 || version.Equals("x", StringComparison.OrdinalIgnoreCase))
            return target;
        var parts = version.Split('.');
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; ++i)
            if (!int.TryParse(parts[i], out numbers[i]))
                return null;
        return target with { VersionText = version, VersionParts = numbers };
    }

    internal string? WarningOn(PackageHost host)
    {
        ReadOnlySpan<int> hostParts = [host.Major, host.Version.Minor, host.Version.Build, host.Version.Revision];
        if (Architecture == host.Architecture && hostParts.StartsWith(VersionParts))
            return null;
        var target = VersionText == null ? OS : $"{OS} {VersionText}";
        return $"Package targets {target} {Architecture}; this system is {host.OS} {host.Major}.{host.Version.Minor}" +
            $" (OS version {host.Version}, {host.Architecture}).";
    }
}
