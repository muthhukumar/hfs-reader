using System.Text;
using Hfs.Core;
using Microsoft.Win32.SafeHandles;

namespace HfsReader.Helper;

public enum MacFormat { Hfs, Apfs, CoreStorage }

/// <summary>A Mac partition on a connected disk. Found without admin rights and without reading its content.</summary>
public sealed record MacPartition(int Disk, int Number, long Offset, long Length, MacFormat Format, string DiskName, bool IsRemovable)
{
    public string Key => $"{Disk}:{Number}:{Offset}:{Length}";
}

public static class DiskScanner
{
    private static readonly Guid HfsType = new("48465300-0000-11aa-aa11-00306543ecac"), ApfsType = new("7c3457ef-0000-11aa-aa11-00306543ecac"), CoreStorageType = new("53746f72-6167-11aa-aa11-00306543ecac");

    public static List<MacPartition> Find()
    {
        var found = new List<MacPartition>();
        for (int d = 0; d < 32; d++) { try { found.AddRange(Partitions(d)); } catch (Exception e) when (e is IOException or ArgumentException) { } }
        return found;
    }

    internal static List<MacPartition> Partitions(int disk)
    {
        var result = new List<MacPartition>();
        using var h = Native.Open($@"\\.\PhysicalDrive{disk}", 0);
        if (h.IsInvalid || Native.Ioctl(h, Native.GetDriveLayoutEx, null, 48 + 144 * 256) is not { Length: >= 48 } b) return result;
        int style = BitConverter.ToInt32(b, 0), count = BitConverter.ToInt32(b, 4); string? name = null; bool removable = false;
        for (int i = 0; i < count && 48 + (i + 1) * 144 <= b.Length; i++)
        {
            var p = b.AsSpan(48 + i * 144, 144);
            MacFormat? f = null;
            if (style == 1) { var t = new Guid(p.Slice(32, 16)); f = t == HfsType ? MacFormat.Hfs : t == ApfsType ? MacFormat.Apfs : t == CoreStorageType ? MacFormat.CoreStorage : null; }
            else if (style == 0) f = p[32] == 0xAF ? MacFormat.Hfs : null;
            if (f == null) continue;
            if (name == null) (name, removable) = Describe(h);
            result.Add(new(disk, BitConverter.ToInt32(p[24..]), BitConverter.ToInt64(p[8..]), BitConverter.ToInt64(p[16..]), f.Value, name, removable));
        }
        return result;
    }

    private static (string, bool) Describe(SafeFileHandle h)
    {
        if (Native.Ioctl(h, Native.StorageQueryProperty, new byte[12], 1024) is not { Length: >= 36 } b) return ("External drive", true);
        string S(int at) { int o = BitConverter.ToInt32(b, at); if (o <= 0 || o >= b.Length) return ""; int e = Array.IndexOf(b, (byte)0, o); return Encoding.ASCII.GetString(b, o, (e < 0 ? b.Length : e) - o).Trim(); }
        string n = $"{S(12)} {S(16)}".Trim(); int bus = BitConverter.ToInt32(b, 28);
        return (n.Length == 0 ? "External drive" : n, b[10] != 0 || bus is 4 or 7 or 12 or 13); // 1394, USB, SD, MMC
    }

    internal static bool HoldsWindows(int disk)
    {
        string root = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
        using var h = Native.Open($@"\\.\{root}", 0);
        if (h.IsInvalid || Native.Ioctl(h, Native.GetVolumeDiskExtents, null, 8 + 24 * 32) is not { Length: >= 8 } b) return true; // when unsure, refuse
        int n = BitConverter.ToInt32(b, 0);
        for (int i = 0; i < n && 8 + (i + 1) * 24 <= b.Length; i++) if (BitConverter.ToInt32(b, 8 + i * 24) == disk) return true;
        return false;
    }
}

/// <summary>
/// Raw access to one HFS+ partition; needs admin rights. Every access is checked against the partition's bounds,
/// and the disk is opened without write permission until <see cref="EnableWrite"/>.
/// </summary>
public sealed class RawPartition : IBlockDevice, IWriteSwitch
{
    private readonly MacPartition _part;
    private SafeFileHandle _h;
    public long Length => _part.Length;
    public int SectorSize { get; }
    public bool CanWrite { get; private set; }

    public RawPartition(MacPartition requested)
    {
        _part = DiskScanner.Partitions(requested.Disk).FirstOrDefault(p => p.Number == requested.Number && p.Offset == requested.Offset && p.Length == requested.Length && p.Format == MacFormat.Hfs)
            ?? throw new HfsException("The drive is no longer connected.");
        _h = OpenDisk(false);
        if (Native.Ioctl(_h, Native.GetGeometry, null, 24) is not { Length: 24 } g) { _h.Dispose(); throw Native.LastError("The drive didn't respond."); }
        SectorSize = BitConverter.ToInt32(g, 20);
        if (SectorSize is < 512 or > 65536 || (SectorSize & (SectorSize - 1)) != 0 || _part.Offset % SectorSize != 0) { _h.Dispose(); throw new HfsException("The drive reports an unusual sector size."); }
    }

    private SafeFileHandle OpenDisk(bool write)
    {
        var h = Native.Open($@"\\.\PhysicalDrive{_part.Disk}", Native.GenericRead | (write ? Native.GenericWrite : 0), write ? Native.WriteThrough : 0);
        return h.IsInvalid ? throw Native.LastError("Windows didn't allow access to the drive.") : h;
    }

    public void EnableWrite()
    {
        if (CanWrite) return;
        if (DiskScanner.HoldsWindows(_part.Disk)) throw new HfsException("This partition is on the same disk as Windows, so editing isn't allowed.");
        if (!DiskScanner.Partitions(_part.Disk).Contains(_part)) throw new HfsException("The drive is no longer connected.");
        var sig = new byte[2]; Read(VolumeHeader.Offset, sig);
        if (!VolumeHeader.HasSignature(sig)) throw new HfsException("This isn't a Mac OS Extended (HFS+) volume.");
        var w = OpenDisk(true); _h.Dispose(); _h = w; CanWrite = true;
    }

    private void Check(long offset, int count) { if (offset < 0 || offset > Length - count) throw new HfsException("Refused access outside the partition."); }

    public void Read(long offset, Span<byte> buffer)
    {
        Check(offset, buffer.Length);
        if (offset % SectorSize == 0 && buffer.Length % SectorSize == 0) { ReadAligned(offset, buffer); return; }
        long start = offset / SectorSize * SectorSize, end = (offset + buffer.Length + SectorSize - 1) / SectorSize * SectorSize;
        var tmp = new byte[end - start]; ReadAligned(start, tmp); tmp.AsSpan((int)(offset - start), buffer.Length).CopyTo(buffer);
    }
    private void ReadAligned(long offset, Span<byte> b)
    {
        while (b.Length > 0)
        {
            int n;
            try { n = RandomAccess.Read(_h, b[..Math.Min(b.Length, 1 << 20)], _part.Offset + offset); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new HfsException("The drive couldn't be read. Check that it's still connected.", e); }
            if (n <= 0) throw new HfsException("The drive returned less data than expected.");
            b = b[n..]; offset += n;
        }
    }
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (!CanWrite) throw new HfsException("This drive is open read-only.");
        Check(offset, data.Length);
        if (offset % SectorSize != 0 || data.Length % SectorSize != 0) throw new HfsException("Refused a misaligned write.");
        try { for (int i = 0; i < data.Length; i += 1 << 20) RandomAccess.Write(_h, data.Slice(i, Math.Min(1 << 20, data.Length - i)), _part.Offset + offset + i); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new HfsException("The drive couldn't be written to. Check that it's still connected.", e); }
    }
    public void Flush()
    {
        if (!CanWrite) return;
        try { RandomAccess.FlushToDisk(_h); } catch (IOException e) { throw new HfsException("The drive didn't confirm that data was saved.", e); }
    }
    public void Dispose() => _h.Dispose();
}
