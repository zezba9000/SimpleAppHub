using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace SimpleAppHub.Services;

internal static partial class InstalledIcons
{
    [SupportedOSPlatform("macos")]
    private static class MacImageIO
    {
        private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string IO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
        private const uint Utf8 = 0x08000100;

        private sealed class Owned(nint handle) : IDisposable
        {
            public nint Handle => handle;
            public void Dispose() { if (handle != 0) CFRelease(handle); }
        }

        internal static string? BundleIconName(byte[] plist)
        {
            using var data = new Owned(CFDataCreate(0, plist, plist.Length));
            if (data.Handle == 0) return null;
            using var dict = new Owned(CFPropertyListCreateWithData(0, data.Handle, 0, 0, 0));
            if (dict.Handle == 0 || CFGetTypeID(dict.Handle) != CFDictionaryGetTypeID()) return null;
            using var key = new Owned(CFStringCreateWithCString(0, "CFBundleIconFile", Utf8));
            var value = CFDictionaryGetValue(dict.Handle, key.Handle);
            if (value == 0 || CFGetTypeID(value) != CFStringGetTypeID()) return null;
            byte[] buffer = new byte[4096];
            return CFStringGetCString(value, buffer, buffer.Length, Utf8) != 0
                ? Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)) : null;
        }

        internal static byte[]? Thumbnail(byte[] icns)
        {
            using var data = new Owned(CFDataCreate(0, icns, icns.Length));
            if (data.Handle == 0) return null;
            using var source = new Owned(CGImageSourceCreateWithData(data.Handle, 0));
            if (source.Handle == 0) return null;
            // ImageIO recognises these exported keys by identity. This dictionary borrows them
            // and its values; keep the CFNumber alive until after thumbnail creation.
            nint io = NativeLibrary.Load(IO), cf = NativeLibrary.Load(CF);
            try
            {
                static nint Symbol(nint lib, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, name));
                int side = IconSide;
                using var number = new Owned(CFNumberCreate(0, 3 /* kCFNumberSInt32Type */, ref side));
                using var options = new Owned(CFDictionaryCreateMutable(0, 2, 0, 0));
                CFDictionarySetValue(options.Handle, Symbol(io, "kCGImageSourceCreateThumbnailFromImageAlways"),
                    Symbol(cf, "kCFBooleanTrue"));
                CFDictionarySetValue(options.Handle, Symbol(io, "kCGImageSourceThumbnailMaxPixelSize"), number.Handle);
                using var image = new Owned(CGImageSourceCreateThumbnailAtIndex(source.Handle, 0, options.Handle));
                if (image.Handle == 0) return null;
                using var output = new Owned(CFDataCreateMutable(0, 0));
                using var png = new Owned(CFStringCreateWithCString(0, "public.png", Utf8));
                using var dest = new Owned(CGImageDestinationCreateWithData(output.Handle, png.Handle, 1, 0));
                if (dest.Handle == 0) return null;
                CGImageDestinationAddImage(dest.Handle, image.Handle, 0);
                if (CGImageDestinationFinalize(dest.Handle) == 0) return null;
                nint length = CFDataGetLength(output.Handle);
                if (length <= 0 || length > ImageLimit) return null;
                var bytes = new byte[(int)length];
                Marshal.Copy(CFDataGetBytePtr(output.Handle), bytes, 0, bytes.Length);
                return bytes;
            }
            finally { NativeLibrary.Free(cf); NativeLibrary.Free(io); }
        }

        [DllImport(CF)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
        [DllImport(CF)] private static extern nint CFDataCreateMutable(nint allocator, nint capacity);
        [DllImport(CF)] private static extern nint CFDataGetLength(nint data);
        [DllImport(CF)] private static extern nint CFDataGetBytePtr(nint data);
        [DllImport(CF)] private static extern void CFRelease(nint value);
        [DllImport(CF)] private static extern nuint CFGetTypeID(nint value);
        [DllImport(CF)] private static extern nuint CFDictionaryGetTypeID();
        [DllImport(CF)] private static extern nuint CFStringGetTypeID();
        [DllImport(CF)] private static extern nint CFPropertyListCreateWithData(nint allocator, nint data, nuint options, nint format, nint error);
        [DllImport(CF)] private static extern nint CFStringCreateWithCString(nint allocator, string str, uint encoding);
        [DllImport(CF)] private static extern byte CFStringGetCString(nint str, [Out] byte[] buffer, nint size, uint encoding);
        [DllImport(CF)] private static extern nint CFDictionaryGetValue(nint dict, nint key);
        [DllImport(CF)] private static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallbacks, nint valueCallbacks);
        [DllImport(CF)] private static extern void CFDictionarySetValue(nint dict, nint key, nint value);
        [DllImport(CF)] private static extern nint CFNumberCreate(nint allocator, int type, ref int value);
        [DllImport(IO)] private static extern nint CGImageSourceCreateWithData(nint data, nint options);
        [DllImport(IO)] private static extern nint CGImageSourceCreateThumbnailAtIndex(nint source, nuint index, nint options);
        [DllImport(IO)] private static extern nint CGImageDestinationCreateWithData(nint data, nint type, nuint count, nint options);
        [DllImport(IO)] private static extern void CGImageDestinationAddImage(nint dest, nint image, nint properties);
        [DllImport(IO)] private static extern byte CGImageDestinationFinalize(nint dest);
    }
}
