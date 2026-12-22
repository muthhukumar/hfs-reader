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
