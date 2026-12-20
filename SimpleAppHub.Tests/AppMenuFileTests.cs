using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;

namespace SimpleAppHub.Tests;

internal static class AppMenuFileTests
{
    public static Task RunAsync()
    {
        DesktopEscaping();
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            var temp = Directory.CreateTempSubdirectory("SimpleAppHub-menu-");
            try { Files(temp.FullName); }
            finally { temp.Delete(true); }
        }
        return Task.CompletedTask;
    }

    private static void DesktopEscaping()
    {
        const string slot = "/data/quo\"te $HOME/Editor/latest";
        const string target = slot + "/back\\slash`x`%f\n\t.txt";
        var text = AppMenuShortcuts.DesktopEntry(" Editor (latest)", slot, target, false, "owner");
        const string expected = """
            [Desktop Entry]
            Type=Application
            Name=\sEditor (latest)
            Exec=xdg-open "/data/quo\\"te \\$HOME/Editor/latest/back\\\\slash\\`x\\`%%f\n\t.txt"
            Path=/data/quo"te $HOME/Editor/latest
            Terminal=false
            X-SimpleAppHub-Slot=owner

            """;
        Check(text == expected.ReplaceLineEndings("\n"), $"Incorrect .desktop escaping:\n{text}");
        Check(AppMenuShortcuts.DesktopEntry("N", "/s", "/s/My App", true, "id").Contains("Exec=\"/s/My App\"\n"),
            "An executable should be launched directly.");
        Check(AppMenuShortcuts.DesktopEntry("N", "/s", "/s/a=b", true, "id").Contains("Exec=nice -n 0 \"/s/a=b\"\n"),
            "An executable with an equals sign cannot be the program part of Exec.");
        Check(AppMenuShortcuts.DesktopEntry("N", "/s", "/s/%u", true, "id").Contains("Exec=nice -n 0 \"/s/%%u\"\n"),
            "Desktop launchers must be able to find the program before expanding percent escapes.");
    }

    private static void Files(string temp)
    {
        var menu = Path.Combine(temp, "menu");
        var service = new AppMenuShortcuts(menu);
        InstalledApp App(string root, ReleaseChannel? channel) => new("demo", "Editor & 100%", "1.0", root, "ignored")
            { TrackedChannel = channel };
        string Target(InstalledApp app, string file)
        {
            var bin = Path.Combine(app.Root, app.Name, app.FolderName, "bin");
            Directory.CreateDirectory(bin);
            string path = Path.Combine(bin, file);
            File.WriteAllText(path, "fixture");
            return path;
        }
        string[] Entries() => Directory.GetFiles(menu, "*", SearchOption.AllDirectories);
        const string rootName = "root %TEMP%";
        var release = App(Path.Combine(temp, rootName), ReleaseChannel.Release);
        var launch = Target(release, "demo %TEMP% & $tool.txt");
        var disabled = new AppMenuShortcuts(null);
        disabled.Write(release, launch);
        disabled.Remove(release);
        Check(!disabled.Enabled && service.Enabled && !Directory.Exists(menu), "Disabled shortcut service touched the menu.");

        service.Write(release, launch);
        string entry = Entries().Single();
        var slot = Path.Combine(release.Root, release.Name, release.FolderName);
        if (OperatingSystem.IsWindows())
        {
            var link = ReadLink(entry);
            Check(link.Target == launch && link.Work == slot && link.Args == "" &&
                link.Description.StartsWith("SimpleAppHub slot: ", StringComparison.Ordinal) &&
                Path.GetFileName(entry) == "Editor & 100% (latest).lnk",
                $"Incorrect native link: '{link.Target}', '{link.Work}', '{link.Description}', '{link.Args}'.");
            var legacy = Path.ChangeExtension(entry, null) + $" [{link.Description.Split(' ')[^1][..16]}].lnk";
            File.Move(entry, legacy);
            service.MigrateWindowsLink(release);
            Check(Entries().Single() == entry && ReadLink(entry).Target == launch, "Legacy shortcut migration failed.");
        }
        else
        {
            var text = File.ReadAllText(entry);
            Check(text.Contains("Name=Editor & 100% (latest)\n") && text.Contains("Exec=xdg-open \"") &&
                text.Contains("Path=" + slot + "\n"), "Incorrect Linux document entry.");
        }

        var pin = App(release.Root, null);
        var beta = App(release.Root, ReleaseChannel.Beta);
        var second = App(Path.Combine(temp, "other"), ReleaseChannel.Release);
        foreach (var other in new[] { pin, beta, second }) service.Write(other, Target(other, "doc.txt"));
        Check(Entries().Length == 4, "Root, channel or pinned shortcuts collided.");
        foreach (var label in new[] { "Editor & 100% (latest-beta)", "Editor & 100% (version 1.0)" })
            Check(Entries().Any(path => OperatingSystem.IsWindows()
                ? Path.GetFileName(path) == label.Replace("(version ", "(") + ".lnk"
                : File.ReadAllText(path).Contains("Name=" + label + "\n")), $"Missing menu label '{label}'.");
        var secondRelease = release with { Version = "2.0", Root = Path.Combine(release.Root, "..", rootName, ".") };
        if (OperatingSystem.IsWindows()) secondRelease = secondRelease with { Root = secondRelease.Root.ToUpperInvariant() };
        var newLaunch = Target(release, "updated.bin");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(newLaunch, File.GetUnixFileMode(newLaunch) | UnixFileMode.UserExecute);
        service.Write(secondRelease, newLaunch);
        Check(Entries().Length == 4, "Update or normalized root created another entry.");
        if (OperatingSystem.IsWindows())
        {
            Check(ReadLink(entry).Target == newLaunch, "Windows update kept the old target.");
            var extended = release.Root.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + release.Root[2..] : @"\\?\" + release.Root;
            service.Write(secondRelease with { Root = extended }, newLaunch);
            Check(Entries().Length == 4 && ReadLink(entry).Target == newLaunch, "Extended root alias changed the slot identity.");
        }
        else Check(File.ReadAllText(entry).Contains("Exec=nice -n 0 \""), "Executable Linux target still used a document opener.");

        byte[] before = File.ReadAllBytes(entry);
        ExpectWriteFailure(() => service.Write(release, Target(pin, "outside.txt")));
        ExpectWriteFailure(() => service.Write(release, Path.Combine(slot, "missing")));
        Check(before.SequenceEqual(File.ReadAllBytes(entry)), "Failed update damaged the previous shortcut.");

        // Even a perfectly valid hub file is foreign if it belongs to a sibling slot.
        var sibling = Entries().First(path => path != entry);
        foreach (byte[] foreign in new[] { File.ReadAllBytes(sibling), "not a shortcut"u8.ToArray() })
        {
            File.WriteAllBytes(entry, foreign);
            if (OperatingSystem.IsWindows())
            {
                service.Write(release, launch);
                Check(Entries().Length == 5, "An occupied Windows shortcut name needs a separate entry.");
            }
            else ExpectWriteFailure(() => service.Write(release, launch));
            service.Remove(release with { LaunchFile = sibling });
            Check(File.ReadAllBytes(entry).SequenceEqual(foreign) && Entries().Length == 4,
                "A foreign menu entry was replaced or deleted, or a temporary file leaked.");
        }
        File.WriteAllBytes(entry, before);
        service.Remove(secondRelease);
        Check(!File.Exists(entry) && Entries().Length == 3, "Remove did not select just its own slot.");
        var remaining = OperatingSystem.IsWindows() ? second with { Name = second.Name.ToUpperInvariant() } : second;
        service.Write(remaining, Target(second, "updated.txt"));
        Check(Entries().Length == 3, "Updating a remaining copy created a duplicate.");
        foreach (var other in new[] { pin, beta, second }) service.Remove(other);
        service.Remove(release);
        Check(Entries().Length == 0 && !Directory.EnumerateDirectories(menu).Any(), "Menu cleanup left files or groups.");
    }

    // Independent readback using Windows' shortcut automation object; nothing is executed.
    [SupportedOSPlatform("windows")]
    private static (string Target, string Work, string Description, string Args) ReadLink(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try { return ((string)link.TargetPath, (string)link.WorkingDirectory, (string)link.Description, (string)link.Arguments); }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    private static void ExpectWriteFailure(Action write)
    {
        try { write(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return; }
        throw new InvalidOperationException("Menu write should have failed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
