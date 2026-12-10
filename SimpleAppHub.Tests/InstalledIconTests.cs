using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using SimpleAppHub.Plugin;
using SimpleAppHub.Services;
using SkiaSharp;

namespace SimpleAppHub.Tests;

internal static class InstalledIconTests
{
    public static Task RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("SimpleAppHub-Icons-").FullName;
        try { CheckSlots(root); }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    private static void CheckSlots(string root)
    {
        string slot = Path.Combine(root, "Artist", "latest-beta");
        string Put(string relative, byte[] contents)
        {
            string path = Path.Combine(slot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, contents);
            return path;
        }
        var app = new InstalledApp("artist", "Artist", "42", root, Put("bin/paint", [])) { TrackedChannel = ReleaseChannel.Beta };
        byte[]? Read() => InstalledIcons.Read(app, default);
        using var bitmap = new SKBitmap(128, 128);
        bitmap.Erase(SKColors.Crimson);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        byte[] art = encoded.ToArray();

        Put("random.png", art);
        Put("share/icons/hicolor/64x64/apps/unrelated.png", art);
        Put("share/applications/org.other.desktop", "[Desktop Entry]\nExec=other\nIcon=unrelated\n"u8.ToArray());
        Check(Read() == null, "Used an unrelated icon from the install.");
        Put("share/icons/hicolor/64x64/apps/palette.png", art);
        Put("share/applications/org.author.Artist.desktop", "[Desktop Entry]\nExec=paint %F\nIcon=palette\n[Desktop Action Help]\nIcon=other"u8.ToArray());
        CheckPng(Read(), SKColors.Crimson);
        File.Delete(Path.Combine(slot, "share/applications/org.author.Artist.desktop"));
        Put("bin/paint.png", art);
        CheckPng(Read(), SKColors.Crimson);
        string launcher = app.LaunchFile;
        app = app with { LaunchFile = "" };
        Check(Read() == null, "Files-only slot picked an icon.");
        app = app with { LaunchFile = Path.Combine(root, "sibling", "other") };
        Directory.CreateDirectory(Path.GetDirectoryName(app.LaunchFile)!);
        File.WriteAllBytes(app.LaunchFile, []);
        File.WriteAllBytes(app.LaunchFile + ".png", art);
        Check(Read() == null, "Sibling slot launcher accepted.");

        app = app with { LaunchFile = launcher };
        string sidecar = Path.Combine(slot, "bin", "paint.png");
        File.WriteAllBytes(sidecar, new byte[1024 * 1024 + 1]);
        Check(Read() == null, "Oversize icon accepted.");
        File.Delete(sidecar);
        var outside = Path.Combine(root, "sibling", "other.png");
        bool symlink = false;
        try { File.CreateSymbolicLink(sidecar, outside); symlink = true; }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException) { }
        if (symlink)
        {
            Check(Read() == null, "Followed an icon symlink outside the install.");
            File.Delete(sidecar);
            var linkDir = Path.Combine(slot, "linked");
            Directory.CreateSymbolicLink(linkDir, Path.GetDirectoryName(outside)!);
            app = app with { LaunchFile = Path.Combine(linkDir, "other") };
            Check(Read() == null, "Followed an intermediate launcher symlink.");
            Directory.Delete(linkDir);
        }
        app = app with { LaunchFile = Put("krita-6.0-x86_64.AppImage", [0x7f, 69, 76, 70]), AppId = "krita" };
        Check(Read() == null, "Bare AppImage picked an unrelated file.");
        Put("usr/share/icons/hicolor/128x128/apps/krita.png", art);
        CheckPng(Read(), SKColors.Crimson);

        if (OperatingSystem.IsLinux() && HasSvgLoader())
        {
            app = app with { AppId = "blender", LaunchFile = Put("blender", []) };
            Put("blender.svg", """<svg xmlns="http://www.w3.org/2000/svg" width="128" height="128"><rect width="128" height="128" fill="#dc143c"/></svg>"""u8.ToArray());
            CheckPng(Read(), SKColors.Crimson);
        }

        app = app with { LaunchFile = Put("Brush.app/Contents/MacOS/brush", []) };
        const string plist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict><key>CFBundleIconFile</key><string>Painting</string></dict></plist>
            """;
        string info = Put("Brush.app/Contents/Info.plist", Encoding.UTF8.GetBytes(plist));
        byte[] icns = [.. "icns"u8, 0, 0, 0, 0, .. "ic07"u8, 0, 0, 0, 0, .. art];
        BinaryPrimitives.WriteInt32BigEndian(icns.AsSpan(4), icns.Length);
        BinaryPrimitives.WriteInt32BigEndian(icns.AsSpan(12), icns.Length - 8);
        var bundleIcon = Put("Brush.app/Contents/Resources/Painting.icns", icns);
        CheckPng(Read(), SKColors.Crimson);
        if (OperatingSystem.IsMacOS())
        {
            File.WriteAllBytes(info, Convert.FromBase64String(
                "YnBsaXN0MDDRAQJfEBBDRkJ1bmRsZUljb25GaWxlWFBhaW50aW5nCAseAAAAAAAAAQEAAAAAAAAAAwAAAAAAAAAAAAAAAAAAACc="));
            CheckPng(Read(), SKColors.Crimson);
        }
        File.WriteAllText(info, plist.Replace("Painting", "../../../../sibling/other.png"));
        Check(Read() == null, "Accepted an escaping bundle icon path.");
        File.WriteAllText(info, plist);
        File.WriteAllBytes(bundleIcon, icns[..20]);
        Check(Read() == null, "Accepted a truncated ICNS container.");

        // A pre-menu marker has only the original fields. Rediscovery must still use its
        // declared executable, not catalog metadata or whatever app registered the .exe extension.
        string pinned = Directory.CreateDirectory(Path.Combine(root, "Old", "1")).FullName;
        string exe = Path.Combine(pinned, "native.exe");
        string assembly = typeof(AppInstaller).Assembly.Location;
        string appHost = Path.ChangeExtension(assembly, ".exe");
        File.Copy(File.Exists(appHost) ? appHost : assembly, exe);
        File.WriteAllText(Path.Combine(pinned, ".simpleapphub-install.json"),
            """{"AppId":"old","Name":"Old","Version":"1","Launch":"native.exe"}""");
        app = TestHost.Installer(root).ListInstalled(root).Single();
        CheckPng(Read(), null);
        File.WriteAllText(exe, "not a portable executable");
        Check(Read() == null, "Malformed EXE returned an icon.");
        File.WriteAllBytes(Path.ChangeExtension(exe, ".png"), art);
        CheckPng(Read(), SKColors.Crimson);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { InstalledIcons.Read(app, cancelled.Token); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Ignored cancellation.");
    }

    private static void CheckPng(byte[]? icon, SKColor? color)
    {
        Check(icon is { Length: > 0 and < 65536 }, "Missing or oversized thumbnail.");
        using var codec = SKCodec.Create(new MemoryStream(icon!));
        Check(codec?.EncodedFormat == SKEncodedImageFormat.Png, "Thumbnail was not PNG.");
        using var image = SKBitmap.Decode(icon!);
        Check(image != null && image.Width is > 0 and <= 64 && image.Height is > 0 and <= 64, "Thumbnail did not decode at icon size.");
        if (color.HasValue) Check(image!.GetPixel(0, 0) == color.Value, "Wrong artwork.");
    }

    private static bool HasSvgLoader()
    {
        try
        {
            nint loader = gdk_pixbuf_loader_new_with_type("svg", 0);
            if (loader == 0) return false;
            gdk_pixbuf_loader_close(loader, 0);
            g_object_unref(loader);
            return true;
        }
        catch (DllNotFoundException) { return false; }
    }

    [DllImport("libgdk_pixbuf-2.0.so.0")] private static extern nint gdk_pixbuf_loader_new_with_type(string type, nint error);
    [DllImport("libgdk_pixbuf-2.0.so.0")] private static extern int gdk_pixbuf_loader_close(nint loader, nint error);
    [DllImport("libgobject-2.0.so.0")] private static extern void g_object_unref(nint value);

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
