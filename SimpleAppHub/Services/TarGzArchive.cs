using System.Buffers.Binary;
using System.IO.Compression;

namespace SimpleAppHub.Services;

internal static class TarGzArchive
{
    internal static async Task ExtractAsync(Stream input, string work, string stage, CancellationToken token)
    {
        // GZipStream checks a present CRC, but .NET can report EOF even if the
        // entire gzip trailer is missing. Verify the single member's trailer
        // against the actual tar, including padding beyond TarReader's end marker.
        await using var spool = !input.CanSeek
            ? new FileStream(Path.Combine(work, "package.tar.gz"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
            : null;
        if (spool != null)
        {
            await input.CopyToAsync(spool, token);
            spool.Position = 0;
        }
        var compressed = spool ?? input;
        long start = compressed.Position;
        if (compressed.Length - start < 18) throw new InvalidDataException("Incomplete gzip package.");
        compressed.Seek(-8, SeekOrigin.End);
        var footer = new byte[8];
        await compressed.ReadExactlyAsync(footer, token);
        compressed.Position = start;

        using var gzip = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new CheckedTarStream(gzip);
        await TarXzArchive.ExtractTarAsync(tar, stage, token);
        await tar.CopyToAsync(Stream.Null, token);
        if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != tar.Crc32 ||
            BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(4)) != tar.Size)
            throw new InvalidDataException("Expected a complete single-member gzip package (CRC32 or size mismatch).");
    }

    // Keep only a running checksum and ISIZE (the uncompressed length modulo 2^32).
    private sealed class CheckedTarStream(Stream source) : Stream
    {
        private static readonly uint[] Table = BuildTable();
        private uint crc = uint.MaxValue;
        internal uint Crc32 => ~crc;
        internal uint Size { get; private set; }

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint value = i;
                for (int bit = 0; bit < 8; bit++)
                    value = (value >> 1) ^ ((value & 1) == 0 ? 0u : 0xedb88320u);
                table[i] = value;
            }
            return table;
        }

        private int Account(ReadOnlySpan<byte> bytes)
        {
            uint running = crc;
            foreach (byte value in bytes)
                running = (running >> 8) ^ Table[(byte)(running ^ value)];
            crc = running;
            Size = unchecked(Size + (uint)bytes.Length);
            return bytes.Length;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int count = await source.ReadAsync(buffer, token);
            return Account(buffer.Span[..count]);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) =>
            Account(buffer.AsSpan(offset, source.Read(buffer, offset, count)));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
