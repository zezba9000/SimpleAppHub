using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace SimpleAppHub.Services;

internal static partial class InstalledIcons
{
    private static string? FindBundle(string slot, string launch)
    {
        // Only a bundle containing this launcher, never an unrelated .app elsewhere in the payload.
        for (var dir = Path.GetDirectoryName(launch); dir != null && Inside(slot, dir); dir = Path.GetDirectoryName(dir))
            if (dir.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                Inside(Path.Combine(dir, "Contents"), launch)) return dir;
        return null;
    }

    private static byte[]? ReadBundle(string slot, string bundle, CancellationToken token)
    {
        string contents = Path.Combine(bundle, "Contents");
        var plist = ReadFile(slot, Path.Combine(contents, "Info.plist"), MetadataLimit);
        if (plist == null) return null;
        string? icon;
        if (plist.AsSpan().StartsWith("bplist00"u8))
            icon = OperatingSystem.IsMacOS() ? MacImageIO.BundleIconName(plist) : null;
        else
        {
            using var xml = XmlReader.Create(new MemoryStream(plist), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = MetadataLimit
            });
            icon = XDocument.Load(xml).Root?.Element("dict")?.Elements("key")
                .FirstOrDefault(k => k.Value == "CFBundleIconFile")?.ElementsAfterSelf().FirstOrDefault()
                is { Name.LocalName: "string" } value ? value.Value : null;
        }
        if (string.IsNullOrWhiteSpace(icon)) return null;
        icon = InstallerFiles.RelativePath(icon);
        if (!Path.HasExtension(icon)) icon += ".icns";
        string path = Path.Combine(contents, "Resources", icon);
        bool icns = path.EndsWith(".icns", StringComparison.OrdinalIgnoreCase);
        var data = ReadFile(slot, path, icns ? 8 * ImageLimit : ImageLimit);
        if (data == null) return null;
        if (!icns) return IconRaster.ToSmallPng(data);
        if (data.Length < 8 || !data.AsSpan(0, 4).SequenceEqual("icns"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(4)) != data.Length) return null;

        // Modern ICNS contains independently decodable frames. Common PNG representations need
        // no native UI initialization; ImageIO handles JPEG 2000 and legacy mask representations.
        (int rank, int start, int size) best = (int.MaxValue, 0, 0);
        int pos = 8;
        for (int n = 0; pos <= data.Length - 8 && n < 256; n++)
        {
            token.ThrowIfCancellationRequested();
            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos + 4));
            if (length < 8 || length > data.Length - pos) return null;
            int side = Encoding.ASCII.GetString(data, pos, 4) switch
            {
                "icp4" => 16, "icp5" or "ic11" => 32, "icp6" or "ic12" => 64, "ic07" => 128,
                "ic08" or "ic13" => 256, "ic09" or "ic14" => 512, "ic10" => 1024, _ => 0
            };
            if (side > 0 && FrameRank(side) < best.rank && length - 8 <= ImageLimit &&
                IsPng(data.AsSpan(pos + 8, length - 8))) best = (FrameRank(side), pos + 8, length - 8);
            pos += length;
        }
        if (pos != data.Length) return null;
        if (best.size > 0 && IconRaster.ToSmallPng(data.AsSpan(best.start, best.size).ToArray()) is { } png) return png;
        return OperatingSystem.IsMacOS() ? MacImageIO.Thumbnail(data) : null;
    }
}
