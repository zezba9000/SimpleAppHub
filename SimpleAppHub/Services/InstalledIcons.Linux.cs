using System.Runtime.InteropServices;
using System.Text;

namespace SimpleAppHub.Services;

internal static partial class InstalledIcons
{
    private static byte[]? ReadNamedIcon(string slot, string launch, string appId, CancellationToken token)
    {
        string dir = Path.GetDirectoryName(launch)!, file = Path.GetFileName(launch);
        bool desktop = file.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase);
        bool appImage = file.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase);
        string stem = Path.GetFileNameWithoutExtension(launch);
        string[] names = new[] { stem, appId }.Where(IsName).Distinct().ToArray();
        string[] roots = new[] { dir, slot }.Distinct().ToArray();
        string[] shares = new[] { Path.Combine(slot, "share"), Path.Combine(slot, "usr", "share") };
        var candidates = new HashSet<string>();

        byte[]? Artwork(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!candidates.Add(path) || !Inside(slot, path) || !File.Exists(path)) return null;
            bool svg = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
            if (svg && !OperatingSystem.IsLinux()) return null;
            var data = ReadFile(slot, path, svg ? MetadataLimit : ImageLimit);
            if (data == null) return null;
            return svg ? SvgThumbnail(data) : IsPng(data) ? IconRaster.ToSmallPng(data) : null;
        }

        byte[]? Named(string name)
        {
            if (!IsName(name)) return null;
            foreach (var root in roots)
                if (Artwork(Path.Combine(root, name + ".png")) is { } direct) return direct;
            foreach (var share in shares)
            {
                var hicolor = Path.Combine(share, "icons", "hicolor");
                if (Directory.Exists(hicolor))
                {
                    foreach (var size in new[] { 64, 96, 128, 48, 256, 32, 512, 24, 16 })
                        if (Artwork(Path.Combine(hicolor, $"{size}x{size}", "apps", name + ".png")) is { } png) return png;
                    if (Artwork(Path.Combine(hicolor, "scalable", "apps", name + ".svg")) is { } scalable) return scalable;
                }
                if (Artwork(Path.Combine(share, "pixmaps", name + ".png")) is { } pixmap) return pixmap;
            }
            foreach (var root in roots)
                if (Artwork(Path.Combine(root, name + ".svg")) is { } svg) return svg; // E.g. Blender portable.
            return null;
        }

        byte[]? FromDesktop(string path, bool matchesName)
        {
            if (!File.Exists(path)) return null;
            var data = ReadFile(slot, path, MetadataLimit);
            if (data == null) return null;
            bool entry = false;
            string? icon = null, exec = null;
            foreach (var raw in Encoding.UTF8.GetString(data).Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) entry = line == "[Desktop Entry]";
                else if (entry && line.StartsWith("Icon=", StringComparison.Ordinal)) icon ??= line[5..];
                else if (entry && line.StartsWith("Exec=", StringComparison.Ordinal)) exec ??= line[5..];
            }
            if (string.IsNullOrWhiteSpace(icon)) return null;
            // A differently named desktop entry must explicitly name the launch executable.
            // No shell parsing or environment expansion.
            var executable = exec?.TrimStart().Split(' ', 2)[0].Trim('"');
            if (!matchesName && (executable == null ||
                (executable != file && executable != launch && executable != "./" + file))) return null;
            if (icon.Contains('/') || icon.Contains('\\') || icon.EndsWith(".png") || icon.EndsWith(".svg"))
            {
                string pathToIcon = Path.IsPathFullyQualified(icon) ? icon :
                    Path.Combine(Path.GetDirectoryName(path)!, InstallerFiles.RelativePath(icon));
                if (Artwork(pathToIcon) is { } explicitIcon) return explicitIcon;
                if (IsName(icon) && (icon.EndsWith(".png") || icon.EndsWith(".svg")))
                    return Named(Path.GetFileNameWithoutExtension(icon));
                return null;
            }
            return Named(icon);
        }

        if (desktop && FromDesktop(launch, true) is { } declared) return declared;
        foreach (var location in roots.Concat(shares.Select(s => Path.Combine(s, "applications"))))
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(location)) continue;
            InstallerFiles.RejectLinks(location);
            foreach (var name in names)
                if (FromDesktop(Path.Combine(location, name + ".desktop"), true) is { } matched) return matched;
            // Handle reverse-DNS desktop filenames. Bound the enumeration *before* filtering.
            foreach (var path in Directory.EnumerateFileSystemEntries(location).Take(32)
                .Where(p => p.EndsWith(".desktop", StringComparison.Ordinal)).Take(4))
                if (FromDesktop(path, false) is { } matched) return matched;
        }
        foreach (var name in names)
            if (Named(name) is { } image) return image;
        if (appImage || file == "AppRun") return Artwork(Path.Combine(dir, ".DirIcon"));
        return null;
    }

    private static bool IsName(string value) =>
        value.Length is > 0 and <= 200 && value[0] != '.' &&
        value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ');

    // Blender's portable archive ships its named SVG next to the executable. GdkPixbuf with
    // the system's librsvg loader rasterizes from memory with no base URI for external files.
    // It is optional: desktops without an SVG loader still support package-local PNG icons.
    private static byte[]? SvgThumbnail(byte[] svg)
    {
        nint loader = 0, output = 0;
        try
        {
            loader = gdk_pixbuf_loader_new_with_type("svg", 0);
            if (loader == 0) return null;
            gdk_pixbuf_loader_set_size(loader, IconSide, IconSide);
            bool written = gdk_pixbuf_loader_write(loader, svg, (nuint)svg.Length, 0) != 0;
            if (gdk_pixbuf_loader_close(loader, 0) == 0 || !written) return null;
            var pixbuf = gdk_pixbuf_loader_get_pixbuf(loader);
            if (pixbuf == 0 || gdk_pixbuf_get_width(pixbuf) > IconSide || gdk_pixbuf_get_height(pixbuf) > IconSide ||
                gdk_pixbuf_save_to_bufferv(pixbuf, out output, out var length, "png", 0, 0, 0) == 0 ||
                length == 0 || length > ImageLimit) return null;
            var png = new byte[(int)length];
            Marshal.Copy(output, png, 0, png.Length);
            return png;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally
        {
            if (output != 0) g_free(output);
            if (loader != 0) g_object_unref(loader);
        }
    }

    private const string Pixbuf = "libgdk_pixbuf-2.0.so.0";
    [DllImport(Pixbuf)] private static extern nint gdk_pixbuf_loader_new_with_type(string type, nint error);
    [DllImport(Pixbuf)] private static extern void gdk_pixbuf_loader_set_size(nint loader, int w, int h);
    [DllImport(Pixbuf)] private static extern int gdk_pixbuf_loader_write(nint loader, byte[] bytes, nuint count, nint error);
    [DllImport(Pixbuf)] private static extern int gdk_pixbuf_loader_close(nint loader, nint error);
    [DllImport(Pixbuf)] private static extern nint gdk_pixbuf_loader_get_pixbuf(nint loader);
    [DllImport(Pixbuf)] private static extern int gdk_pixbuf_get_width(nint pixbuf);
    [DllImport(Pixbuf)] private static extern int gdk_pixbuf_get_height(nint pixbuf);
    [DllImport(Pixbuf)] private static extern int gdk_pixbuf_save_to_bufferv(nint pixbuf, out nint buffer, out nuint size, string type, nint keys, nint values, nint error);
    [DllImport("libglib-2.0.so.0")] private static extern void g_free(nint value);
    [DllImport("libgobject-2.0.so.0")] private static extern void g_object_unref(nint value);
}
