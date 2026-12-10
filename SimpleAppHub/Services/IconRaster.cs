using System.Buffers.Binary;
using SkiaSharp;

namespace SimpleAppHub.Services;

internal static class IconRaster
{
    private const int MaxSourceSide = 1024, MaxIconSide = 64;

    // Callers bound the encoded input size. Only a successfully decoded frame's pixels,
    // never the original container, are passed on to the UI.
    internal static byte[]? ToSmallPng(byte[] bytes)
    {
        // Bound ICO's directory before asking Skia to inspect its embedded images.
        if (bytes.Length < 6 || (bytes.AsSpan(0, 4).SequenceEqual("\0\0\u0001\0"u8) &&
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)) > 64)) return null;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Ico or
            SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp)) return null;
        var (w, h) = (codec.Info.Width, codec.Info.Height);
        if (w is <= 0 or > MaxSourceSide || h is <= 0 or > MaxSourceSide) return null;
        using var bitmap = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) return null;
        int side = Math.Max(w, h);
        using var resized = side > MaxIconSide ? bitmap.Resize(new SKSizeI(Math.Max(1, w * MaxIconSide / side),
            Math.Max(1, h * MaxIconSide / side)), new SKSamplingOptions(SKFilterMode.Linear)) : null;
        if (side > MaxIconSide && resized is null) return null;
        using var png = (resized ?? bitmap).Encode(SKEncodedImageFormat.Png, 100);
        return png?.ToArray();
    }
}
