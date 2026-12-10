using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace SimpleAppHub.Services;

internal static partial class InstalledIcons
{
    // Read the first RT_GROUP_ICON (the executable's default icon), then its selected RT_ICON.
    // PEReader reads headers lazily. Seek to bounded resource records, never load the executable
    // or map/copy its whole resource section; portable applications can be hundreds of MB.
    private static byte[]? ReadExe(string launch)
    {
        if (new FileInfo(launch).Length < 64) return null;
        using var file = File.OpenRead(launch);
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        if (headers.PEHeader?.ResourceTableDirectory is not { Size: >= 16 } table ||
            !headers.TryGetDirectoryOffset(table, out int start)) return null;

        byte[] At(int offset, int size)
        {
            if (offset < 0 || size < 0 || (long)offset + size > table.Size ||
                (long)start + offset + size > file.Length) throw new InvalidDataException("Invalid PE resource offset.");
            file.Position = (long)start + offset;
            var bytes = new byte[size];
            file.ReadExactly(bytes);
            return bytes;
        }

        static int U16(byte[] b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
        static int I32(byte[] b, int i) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i));

        int Entry(int offset, int? id, bool directory)
        {
            var header = At(offset, 16);
            int count = U16(header, 12) + U16(header, 14);
            if (count > 4096) return -1;
            var entries = At(checked(offset + 16), count * 8);
            for (int i = 0; i < entries.Length; i += 8)
            {
                int child = I32(entries, i + 4);
                if ((!id.HasValue || I32(entries, i) == id) && (child < 0) == directory)
                    return child & int.MaxValue;
            }
            return -1;
        }

        byte[]? Resource(int type, int? name, int max)
        {
            int types = Entry(0, type, true);
            int names = types < 0 ? -1 : Entry(types, name, true);
            int lang = names < 0 ? -1 : Entry(names, null, false);
            if (lang < 0) return null;
            byte[] leaf = At(lang, 16);
            long offset = (long)I32(leaf, 0) - table.RelativeVirtualAddress;
            int size = I32(leaf, 4);
            return offset is >= 0 and <= int.MaxValue && size > 0 && size <= max ? At((int)offset, size) : null;
        }

        var group = Resource(14, null, 6 + 14 * 128);
        if (group == null || group.Length < 6 || U16(group, 0) != 0 || U16(group, 2) != 1) return null;
        int count = U16(group, 4);
        if (count == 0 || group.Length != 6 + count * 14) return null;
        // Prefer a 64px rendition, then downscaling a larger one, then the largest smaller one.
        var preferred = Enumerable.Range(0, count).Select(i => 6 + i * 14)
            .OrderBy(i => FrameRank(group[i] == 0 ? 256 : group[i])).ThenByDescending(i => U16(group, i + 6)).First();
        var image = Resource(3, U16(group, preferred + 12), ImageLimit);
        if (image == null || I32(group, preferred + 8) != image.Length) return null;
        // RT_ICON is one PNG or icon DIB. Supply an ICO directory so Skia handles masks/alpha.
        byte[] ico = new byte[22 + image.Length];
        ico[2] = ico[4] = 1;
        group.AsSpan(preferred, 12).CopyTo(ico.AsSpan(6));
        ico[18] = 22;
        image.CopyTo(ico, 22);
        return IconRaster.ToSmallPng(ico);
    }
}
