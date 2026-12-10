using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SimpleAppHub.Services;

internal sealed partial class AppMenuShortcuts
{
    private const string SlotKey = "X-SimpleAppHub-Slot=";

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "access")]
    private static extern int Access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [SupportedOSPlatform("linux")]
    private static bool CanExecute(string path) => Access(path, 1 /* X_OK */) == 0;

    internal static string DesktopEntry(string name, string slot, string launch, bool executable, string id)
    {
        // Desktop Entry has two separate escape layers: Exec token quoting first;
        // then string escaping for the entire value. Percent is a field-code prefix.
        var argument = "\"" + launch.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("`", "\\`").Replace("$", "\\$").Replace("%", "%%") + "\"";
        // '=' is forbidden in the *program* part of Exec. GLib also checks for that
        // program before expanding '%%' to '%'. For these paths POSIX nice with a
        // zero adjustment passes the target through as an ordinary argument.
        var command = !executable ? "xdg-open " : launch.AsSpan().ContainsAny('=', '%') ? "nice -n 0 " : "";
        return "[Desktop Entry]\nType=Application\n" +
            $"Name={EscapeValue(name)}\nExec={EscapeValue(command + argument)}\nPath={EscapeValue(slot)}\n" +
            $"Terminal=false\n{SlotKey}{id}\n";
    }

    private static string EscapeValue(string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
        // Unescaped leading spaces after '=' may be discarded by desktop entry parsers.
        int spaces = value.Length - value.TrimStart(' ').Length;
        return spaces == 0 ? escaped : string.Concat(Enumerable.Repeat("\\s", spaces)) + escaped[spaces..];
    }

    private static bool OwnsDesktopEntry(string path, string id)
    {
        using var file = File.OpenRead(path);
        if (file.Length > 1024 * 1024) return false;
        using var reader = new StreamReader(file);
        bool main = false, ours = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('['))
            {
                if (main) break; // keys in other groups (such as Desktop Actions) aren't ownership.
                main = line == "[Desktop Entry]";
            }
            else if (main && line.StartsWith(SlotKey, StringComparison.Ordinal))
            {
                if (ours || line != SlotKey + id) return false;
                ours = true;
            }
        }
        return ours;
    }
}
