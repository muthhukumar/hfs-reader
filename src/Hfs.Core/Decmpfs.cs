using System.IO.Compression;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Hfs.Core;

/// <summary>Files macOS stores compressed (mostly app and system files).</summary>
internal static class Decmpfs
{
    public const string AttributeName = "com.apple.decmpfs";
    private const int Chunk = 65536;

    public static long? UncompressedSize(byte[]? a) =>
        a is { Length: >= 16 } && a.AsSpan(0, 4).SequenceEqual("fpmc"u8) && ReadInt64LittleEndian(a.AsSpan(8)) is >= 0 and var n ? n : null;

    public static Stream Open(byte[] a, Func<Stream> resourceFork)
    {
        long size = UncompressedSize(a) ?? throw new HfsException("This file's compressed data is damaged.");
        switch (ReadUInt32LittleEndian(a.AsSpan(4)))
        {
            case 1: return new MemoryStream(a[16..], false);
            case 3: return new MemoryStream(size > 1 << 24 ? throw Bad() : Inflate(a.AsSpan(16), (int)size), false);
            case 4: return new ZlibForkStream(resourceFork(), size);
            default: throw new HfsException("This file uses a macOS compression type this app can't read (LZVN or LZFSE).");
        }
    }
    private static HfsException Bad() => new("This file's compressed data is damaged.");

    private static byte[] Inflate(ReadOnlySpan<byte> src, int size)
    {
        var dst = new byte[size];
        if (src.Length > 0 && (src[0] & 0x0F) == 0x0F)
        {
            if (src.Length - 1 < size) throw Bad();
            src.Slice(1, size).CopyTo(dst); return dst;
        }
        try { using var z = new ZLibStream(new MemoryStream(src.ToArray()), CompressionMode.Decompress); z.ReadExactly(dst); }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { throw Bad(); }
        return dst;
    }

    private sealed class ZlibForkStream : Stream
    {
        private readonly Stream _fork; private readonly long _length, _base; private readonly (uint Off, uint Len)[] _table;
        private long _pos; private int _loaded = -1; private byte[] _chunk = [];
        public ZlibForkStream(Stream fork, long length)
        {
            _fork = fork; _length = length;
            var h = new byte[4]; fork.ReadExactly(h);
            _base = ReadUInt32BigEndian(h) + 4L;
            fork.Position = _base; fork.ReadExactly(h);
            uint count = ReadUInt32LittleEndian(h);
            if (count != (length + Chunk - 1) / Chunk) throw Bad();
            var t = new byte[count * 8]; fork.ReadExactly(t);
            _table = new (uint, uint)[count];
            for (int i = 0; i < count; i++) _table[i] = (ReadUInt32LittleEndian(t.AsSpan(i * 8)), ReadUInt32LittleEndian(t.AsSpan(i * 8 + 4)));
        }
        public override int Read(byte[] b, int o, int c) => Read(b.AsSpan(o, c));
        public override int Read(Span<byte> buffer)
        {
            if (_pos >= _length || buffer.Length == 0) return 0;
            int i = (int)(_pos / Chunk), within = (int)(_pos % Chunk);
            if (i != _loaded)
            {
                if (_table[i].Len > Chunk * 2) throw Bad();
                var src = new byte[_table[i].Len]; _fork.Position = _base + _table[i].Off; _fork.ReadExactly(src);
                _chunk = Inflate(src, (int)Math.Min(Chunk, _length - (long)i * Chunk)); _loaded = i;
            }
            int n = Math.Min(buffer.Length, _chunk.Length - within);
            _chunk.AsSpan(within, n).CopyTo(buffer); _pos += n; return n;
        }
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _pos; set => _pos = value; }
        public override long Seek(long o, SeekOrigin s) => _pos = s switch { SeekOrigin.Begin => o, SeekOrigin.Current => _pos + o, _ => _length + o };
        public override void Flush() { }
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
