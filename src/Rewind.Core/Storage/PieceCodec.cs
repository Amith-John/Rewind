using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Rewind.Core.Storage;

/// <summary>Turns a piece into what is stored, and back: compressed when that helps, then encrypted when there is a key.</summary>
internal static class PieceCodec
{
    private const byte Raw = 0, Brotli = 1, Sealed = 2;
    public const int MostStored = ObjectStore.MaxPieceBytes + 2 + BackupKey.Overhead;

    public delegate void Writer(ReadOnlySpan<byte> stored);

    public static string NameOf(ReadOnlySpan<byte> piece) => Convert.ToHexStringLower(SHA256.HashData(piece));

    public static void Pack(ReadOnlySpan<byte> piece, string hash, BackupKey? key, Writer write)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(piece.Length + 1);
        try
        {
            // Compression only wins if the result fits in less room than the original.
            var room = Math.Max(0, piece.Length - 1);
            int length;
            if (BrotliEncoder.TryCompress(piece, buffer.AsSpan(1, room), out var written, quality: 1, window: 22))
            {
                buffer[0] = Brotli;
                length = written + 1;
            }
            else
            {
                buffer[0] = Raw;
                piece.CopyTo(buffer.AsSpan(1));
                length = piece.Length + 1;
            }
            if (key is null) write(buffer.AsSpan(0, length));
            else write([Sealed, .. key.Seal(buffer.AsSpan(0, length), "piece " + hash)]);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Null when it is damaged.</summary>
    public static byte[]? Unpack(ReadOnlyMemory<byte> stored, string hash, BackupKey? key)
    {
        if (key is not null)
        {
            // Nothing unencrypted is accepted here, or somebody could slip their own files into the backup.
            if (stored.Length == 0 || stored.Span[0] != Sealed || key.Open(stored.Span[1..], "piece " + hash) is not { } opened) return null;
            stored = opened;
        }
        var piece = Expand(stored);
        return piece is not null && NameOf(piece) == hash ? piece : null;
    }

    private static byte[]? Expand(ReadOnlyMemory<byte> stored)
    {
        if (stored.Length == 0) return null;
        if (stored.Span[0] == Raw) return stored.Length - 1 > ObjectStore.MaxPieceBytes ? null : stored[1..].ToArray();
        if (stored.Span[0] != Brotli) return null;
        try
        {
            using var input = new BrotliStream(new ReadOnlySequenceStream(stored[1..]), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[81_920];
            for (int read; (read = input.Read(chunk)) > 0;)
            {
                if (output.Length + read > ObjectStore.MaxPieceBytes) return null;
                output.Write(chunk, 0, read);
            }
            return output.ToArray();
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException) { return null; }
    }

    private sealed class ReadOnlySequenceStream(ReadOnlyMemory<byte> bytes) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, bytes.Length - _at);
            bytes.Span.Slice(_at, count).CopyTo(buffer);
            _at += count;
            return count;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
