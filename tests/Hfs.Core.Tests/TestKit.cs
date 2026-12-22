using ImageGen;
namespace Hfs.Core.Tests;

internal static class Kit
{
    public static MemoryDevice Blank(int mb = 16, FormatOptions? o = null) { var d = new MemoryDevice(new byte[mb << 20]); HfsFormatter.Format(d, o); return d; }
    public static HfsVolume Editable(IBlockDevice d) { var v = HfsVolume.Open(d); v.EnableEditing(); return v; }
    public static byte[] Bytes(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    public static HfsEntry Put(this HfsVolume v, uint parent, string name, byte[] data) => v.CreateFile(parent, name, new MemoryStream(data), data.Length);
    public static byte[] ReadAll(this HfsVolume v, HfsEntry e) { using var s = v.OpenRead(e); var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }
    public static void Healthy(this HfsVolume v) => Assert.Equal("healthy", v.Check().ToString());
}

/// <summary>Records every write so a run can be replayed up to any point.</summary>
internal sealed class RecordingDevice(MemoryDevice inner) : IBlockDevice
{
    public List<(long Off, byte[] Data)?> Log { get; } = []; // null marks a flush
    public long Length => inner.Length; public bool CanWrite => true; public int SectorSize => 512;
    public void Read(long o, Span<byte> b) => inner.Read(o, b);
    public void Write(long o, ReadOnlySpan<byte> d) { Assert.Equal(0, o % 512); Assert.Equal(0, d.Length % 512); Log.Add((o, d.ToArray())); inner.Write(o, d); }
    public void Flush() => Log.Add(null);
    public void Dispose() { }
}

/// <summary>Fails permanently after a number of writes.</summary>
internal sealed class FailingDevice(MemoryDevice inner, int after) : IBlockDevice
{
    private int _left = after;
    public long Length => inner.Length; public bool CanWrite => true; public int SectorSize => 512;
    public void Read(long o, Span<byte> b) => inner.Read(o, b);
    public void Write(long o, ReadOnlySpan<byte> d) { if (_left-- <= 0) throw new IOException("unplugged"); inner.Write(o, d); }
    public void Flush() { if (_left <= 0) throw new IOException("unplugged"); }
    public void Dispose() { }
}

/// <summary>A file whose only content is one marker per MB, so terabytes of zeros cost nothing.</summary>
internal sealed class Pattern(long size) : Stream
{
    public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false; public override long Length => size; public override long Position { get; set; }
    public override int Read(byte[] b, int o, int c) => Read(b.AsSpan(o, c));
    public override int Read(Span<byte> b)
    {
        int n = (int)Math.Min(b.Length, size - Position); b[..n].Clear();
        for (long mb = Position >> 20; mb << 20 < Position + n; mb++) for (int k = 0; k < 8; k++) { long at = (mb << 20) + k - Position; if (at >= 0 && at < n) b[(int)at] = (byte)(mb >> k | 1); }
        // The boundaries the test looks at get their own values.
        foreach (long m in new[] { (1L << 32) - 1, 1L << 32, size - 1 }) if (m >= Position && m < Position + n) b[(int)(m - Position)] = 0xA5;
        Position += n; return n;
    }
    public override void Flush() { } public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

/// <summary>Stores only 4 KB pages that aren't all zero.</summary>
internal sealed class SparseDevice(long length) : IBlockDevice
{
    private readonly Dictionary<long, byte[]> _pages = [];
    public static SparseDevice Formatted(long n) { var d = new SparseDevice(n); HfsFormatter.Format(d); return d; }
    public long Length => length; public bool CanWrite => true; public int SectorSize => 512;
    public void Read(long o, Span<byte> b) { for (int i = 0; i < b.Length;) { long p = (o + i) >> 12; int at = (int)((o + i) & 4095), n = Math.Min(4096 - at, b.Length - i); if (_pages.TryGetValue(p, out var g)) g.AsSpan(at, n).CopyTo(b[i..]); else b.Slice(i, n).Clear(); i += n; } }
    public void Write(long o, ReadOnlySpan<byte> b)
    {
        for (int i = 0; i < b.Length;)
        {
            long p = (o + i) >> 12; int at = (int)((o + i) & 4095), n = Math.Min(4096 - at, b.Length - i); var part = b.Slice(i, n);
            if (_pages.TryGetValue(p, out var g)) part.CopyTo(g.AsSpan(at)); else if (part.ContainsAnyExcept((byte)0)) { g = new byte[4096]; part.CopyTo(g.AsSpan(at)); _pages[p] = g; }
            i += n;
        }
    }
    public void Flush() { } public void Dispose() { }
}
