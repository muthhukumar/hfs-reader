namespace Hfs.Core;

/// <summary>Any failure caused by the volume or by a refused operation. The message is shown to the user.</summary>
public class HfsException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Byte-addressed storage holding one HFS+ volume (a partition, an image, or a test buffer).</summary>
public interface IBlockDevice : IDisposable
{
    long Length { get; }
    bool CanWrite { get; }
    int SectorSize { get; }
    void Read(long offset, Span<byte> buffer);
    void Write(long offset, ReadOnlySpan<byte> data);
    /// <summary>Returns only once everything written so far is on stable storage.</summary>
    void Flush();
}

/// <summary>A device that starts read-only and must be switched explicitly before it accepts writes.</summary>
public interface IWriteSwitch { void EnableWrite(); }

public sealed class FileDevice : IBlockDevice, IWriteSwitch
{
    private readonly string _path;
    private FileStream _file;
    public FileDevice(string path, bool writable = false) { _path = path; _file = Open(writable); CanWrite = writable; }
    private FileStream Open(bool writable) => new(_path, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read,
        writable ? FileShare.Read : FileShare.ReadWrite, 0, FileOptions.RandomAccess);
    public void EnableWrite()
    {
        if (CanWrite) return;
        _file.Dispose();
        try { _file = Open(true); CanWrite = true; }
        catch { _file = Open(false); throw; }
    }
    public long Length => _file.Length;
    public bool CanWrite { get; private set; }
    public int SectorSize => 512;
    public void Read(long offset, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            int n = RandomAccess.Read(_file.SafeFileHandle, buffer, offset);
            if (n <= 0) throw new HfsException("Tried to read past the end of the disk image.");
            buffer = buffer[n..]; offset += n;
        }
    }
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (!CanWrite) throw new HfsException("The disk image is open read-only.");
        if (offset < 0 || offset + data.Length > Length) throw new HfsException("Refused a write outside the disk image.");
        RandomAccess.Write(_file.SafeFileHandle, data, offset);
    }
    public void Flush() { if (CanWrite) _file.Flush(true); }
    public void Dispose() => _file.Dispose();
}

/// <summary>In-memory storage, for tests.</summary>
public sealed class MemoryDevice(byte[] data) : IBlockDevice
{
    public byte[] Data { get; } = data;
    public long Length => Data.Length;
    public bool CanWrite => true;
    public int SectorSize => 512;
    public void Read(long offset, Span<byte> buffer) => Data.AsSpan(checked((int)offset), buffer.Length).CopyTo(buffer);
    public void Write(long offset, ReadOnlySpan<byte> data) => data.CopyTo(Data.AsSpan(checked((int)offset), data.Length));
    public void Flush() { }
    public void Dispose() { }
}

/// <summary>A window onto part of another device.</summary>
public sealed class SubDevice(IBlockDevice inner, long start, long length, bool allowWrite = true, bool ownsInner = true) : IBlockDevice, IWriteSwitch
{
    public void EnableWrite() { if (allowWrite) (inner as IWriteSwitch)?.EnableWrite(); }
    public long Length => length;
    public bool CanWrite => allowWrite && inner.CanWrite;
    public int SectorSize => inner.SectorSize;
    private void Check(long offset, int count)
    {
        if (offset < 0 || count < 0 || offset > length - count) throw new HfsException("Refused access outside the partition.");
    }
    public void Read(long offset, Span<byte> buffer) { Check(offset, buffer.Length); inner.Read(start + offset, buffer); }
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (!CanWrite) throw new HfsException("This volume is open read-only.");
        Check(offset, data.Length); inner.Write(start + offset, data);
    }
    public void Flush() => inner.Flush();
    public void Dispose() { if (ownsInner) inner.Dispose(); }
}

/// <summary>
/// Copy-on-write layer: reads fall through to <paramref name="inner"/>, writes are kept in a temp file.
/// The inner device never receives a write. Used to exercise writes against a real drive safely.
/// </summary>
public sealed class OverlayDevice(IBlockDevice inner, bool ownsInner = true) : IBlockDevice
{
    private const int Page = 4096;
    private readonly Dictionary<long, long> _map = [];
    private readonly FileStream _temp = new(Path.Combine(Path.GetTempPath(), "hfsr-" + Guid.NewGuid().ToString("N") + ".tmp"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
    private long _next;
    public long Length => inner.Length;
    public bool CanWrite => true;
    public int SectorSize => inner.SectorSize;
    public long OverlayBytes => _next;
    public void Read(long offset, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            long page = offset / Page; int within = (int)(offset % Page);
            int n = Math.Min(Page - within, buffer.Length);
            if (_map.TryGetValue(page, out long at))
            {
                _temp.Position = at + within; _temp.ReadExactly(buffer[..n]);
            }
            else
            {
                while (n < buffer.Length && !_map.ContainsKey((offset + n) / Page)) n = Math.Min(buffer.Length, n + Page);
                inner.Read(offset, buffer[..n]);
            }
            buffer = buffer[n..]; offset += n;
        }
    }
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        Span<byte> tmp = stackalloc byte[Page];
        while (data.Length > 0)
        {
            long page = offset / Page; int within = (int)(offset % Page);
            int n = Math.Min(Page - within, data.Length);
            if (!_map.TryGetValue(page, out long at))
            {
                tmp.Clear();
                if (n < Page) inner.Read(page * Page, tmp[..(int)Math.Min(Page, inner.Length - page * Page)]);
                at = _next; _next += Page;
                _temp.Position = at; _temp.Write(tmp);
                _map[page] = at;
            }
            _temp.Position = at + within; _temp.Write(data[..n]);
            data = data[n..]; offset += n;
        }
    }
    public void Flush() { }
    public void Dispose() { _temp.Dispose(); if (ownsInner) inner.Dispose(); }
}
