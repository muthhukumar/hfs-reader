using System.Buffers.Binary;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Hfs.Core;

public readonly record struct Extent(uint Start, uint Count) { public uint End => Start + Count; }

public sealed class ForkData
{
    public const int Size = 80;
    public ulong LogicalSize; public uint ClumpSize; public uint TotalBlocks;
    public Extent[] Extents = new Extent[8];

    public static ForkData Parse(ReadOnlySpan<byte> b)
    {
        var f = new ForkData { LogicalSize = ReadUInt64BigEndian(b), ClumpSize = ReadUInt32BigEndian(b[8..]), TotalBlocks = ReadUInt32BigEndian(b[12..]) };
        ReadExtents(b[16..], f.Extents);
        return f;
    }
    public static void ReadExtents(ReadOnlySpan<byte> b, Span<Extent> into)
    {
        for (int i = 0; i < 8; i++) into[i] = new(ReadUInt32BigEndian(b[(i * 8)..]), ReadUInt32BigEndian(b[(i * 8 + 4)..]));
    }
    public static void WriteExtents(Span<byte> b, ReadOnlySpan<Extent> from)
    {
        b[..64].Clear();
        for (int i = 0; i < from.Length; i++) { WriteUInt32BigEndian(b[(i * 8)..], from[i].Start); WriteUInt32BigEndian(b[(i * 8 + 4)..], from[i].Count); }
    }
    public void Write(Span<byte> b)
    {
        WriteUInt64BigEndian(b, LogicalSize); WriteUInt32BigEndian(b[8..], ClumpSize); WriteUInt32BigEndian(b[12..], TotalBlocks);
        WriteExtents(b[16..], Extents);
    }
}

public sealed class VolumeHeader
{
    public const int Size = 512, Offset = 1024;
    public const uint AttrUnmounted = 1 << 8, AttrInconsistent = 1 << 11, AttrIdsReused = 1 << 12, AttrJournaled = 1 << 13, AttrSoftLock = 1 << 15;
    public const uint MountedJournaled = 0x4846534A; // 'HFSJ'

    private readonly byte[] _raw;
    private VolumeHeader(byte[] raw) => _raw = raw;
    public static VolumeHeader Parse(ReadOnlySpan<byte> b)
    {
        var h = new VolumeHeader(b[..Size].ToArray());
        h.Allocation = ForkData.Parse(b[112..]); h.ExtentsFile = ForkData.Parse(b[192..]); h.Catalog = ForkData.Parse(b[272..]);
        h.Attributes = ForkData.Parse(b[352..]); h.Startup = ForkData.Parse(b[432..]);
        return h;
    }
    public static bool HasSignature(ReadOnlySpan<byte> b) => ReadUInt16BigEndian(b) is 0x482B or 0x4858;
    private uint U(int o) => ReadUInt32BigEndian(_raw.AsSpan(o));
    private void U(int o, uint v) => WriteUInt32BigEndian(_raw.AsSpan(o), v);
    public ushort Signature => ReadUInt16BigEndian(_raw);
    public bool IsHfsx => Signature == 0x4858;
    public ushort Version => ReadUInt16BigEndian(_raw.AsSpan(2));
    public uint AttributeBits { get => U(4); set => U(4, value); }
    public uint LastMountedVersion { get => U(8); set => U(8, value); }
    public uint JournalInfoBlock => U(12);
    public uint CreateDate => U(16);
    public uint ModifyDate { get => U(20); set => U(20, value); }
    public uint FileCount { get => U(32); set => U(32, value); }
    public uint FolderCount { get => U(36); set => U(36, value); }
    public uint BlockSize => U(40);
    public uint TotalBlocks => U(44);
    public uint FreeBlocks { get => U(48); set => U(48, value); }
    public uint NextAllocation { get => U(52); set => U(52, value); }
    public uint NextCatalogId { get => U(64); set => U(64, value); }
    public uint WriteCount { get => U(68); set => U(68, value); }
    public ForkData Allocation = null!, ExtentsFile = null!, Catalog = null!, Attributes = null!, Startup = null!;
    public byte[] ToBytes()
    {
        var b = (byte[])_raw.Clone();
        Allocation.Write(b.AsSpan(112)); ExtentsFile.Write(b.AsSpan(192)); Catalog.Write(b.AsSpan(272));
        Attributes.Write(b.AsSpan(352)); Startup.Write(b.AsSpan(432));
        return b;
    }
}

public static class HfsDate
{
    private static readonly DateTime Epoch = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public static DateTime? ToUtc(uint v) => v == 0 ? null : Epoch.AddSeconds(v);
    public static uint FromUtc(DateTime utc)
    {
        double s = (utc.ToUniversalTime() - Epoch).TotalSeconds;
        return s <= 1 ? 1 : s >= uint.MaxValue ? uint.MaxValue : (uint)s;
    }
    public static uint Now => FromUtc(DateTime.UtcNow);
}

public static class CatalogId
{
    public const uint RootParent = 1, Root = 2, Extents = 3, Catalog = 4, BadBlocks = 5, Allocation = 6, Startup = 7, Attributes = 8, FirstUser = 16;
}

/// <summary>Builders and readers for B-tree keys. Every key starts with its own 16-bit length.</summary>
public static class Keys
{
    public static byte[] Catalog(uint parent, string diskName)
    {
        var k = new byte[8 + diskName.Length * 2];
        WriteUInt16BigEndian(k, (ushort)(k.Length - 2)); WriteUInt32BigEndian(k.AsSpan(2), parent);
        WriteUInt16BigEndian(k.AsSpan(6), (ushort)diskName.Length);
        Encoding.BigEndianUnicode.GetBytes(diskName, k.AsSpan(8));
        return k;
    }
    public static uint CatalogParent(ReadOnlySpan<byte> k) => ReadUInt32BigEndian(k[2..]);
    public static ReadOnlySpan<byte> CatalogName(ReadOnlySpan<byte> k) => k.Slice(8, ReadUInt16BigEndian(k[6..]) * 2);
    public static string CatalogNameString(ReadOnlySpan<byte> k) => Utf16(CatalogName(k));
    /// <summary>Lossless even for unpaired surrogates, unlike Encoding.</summary>
    public static string Utf16(ReadOnlySpan<byte> be)
    {
        var c = new char[be.Length / 2];
        for (int i = 0; i < c.Length; i++) c[i] = (char)(be[i * 2] << 8 | be[i * 2 + 1]);
        return new string(c);
    }
    public static int CompareCatalog(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, bool binary)
    {
        int c = CatalogParent(a).CompareTo(CatalogParent(b));
        return c != 0 ? c : binary ? HfsText.CompareBinary(CatalogName(a), CatalogName(b)) : HfsText.CompareFolded(CatalogName(a), CatalogName(b));
    }

    public static byte[] Extents(uint fileId, bool resource, uint startBlock)
    {
        var k = new byte[12];
        WriteUInt16BigEndian(k, 10); k[2] = resource ? (byte)0xFF : (byte)0;
        WriteUInt32BigEndian(k.AsSpan(4), fileId); WriteUInt32BigEndian(k.AsSpan(8), startBlock);
        return k;
    }
    public static int CompareExtents(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int c = ReadUInt32BigEndian(a[4..]).CompareTo(ReadUInt32BigEndian(b[4..]));
        if (c != 0) return c;
        c = a[2].CompareTo(b[2]);
        return c != 0 ? c : ReadUInt32BigEndian(a[8..]).CompareTo(ReadUInt32BigEndian(b[8..]));
    }

    public static byte[] Attribute(uint fileId, string name, uint startBlock = 0)
    {
        var k = new byte[14 + name.Length * 2];
        WriteUInt16BigEndian(k, (ushort)(k.Length - 2)); WriteUInt32BigEndian(k.AsSpan(4), fileId);
        WriteUInt32BigEndian(k.AsSpan(8), startBlock); WriteUInt16BigEndian(k.AsSpan(12), (ushort)name.Length);
        Encoding.BigEndianUnicode.GetBytes(name, k.AsSpan(14));
        return k;
    }
    public static uint AttributeFile(ReadOnlySpan<byte> k) => ReadUInt32BigEndian(k[4..]);
    public static ReadOnlySpan<byte> AttributeName(ReadOnlySpan<byte> k) => k.Slice(14, ReadUInt16BigEndian(k[12..]) * 2);
    public static int CompareAttributes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int c = AttributeFile(a).CompareTo(AttributeFile(b));
        if (c != 0) return c;
        c = HfsText.CompareBinary(AttributeName(a), AttributeName(b));
        return c != 0 ? c : ReadUInt32BigEndian(a[8..]).CompareTo(ReadUInt32BigEndian(b[8..]));
    }
}

/// <summary>Field offsets inside catalog file and folder records.</summary>
public static class CatRec
{
    public const int FolderSize = 88, FileSize = 248;
    public const ushort Folder = 1, File = 2, FolderThread = 3, FileThread = 4;
    public const ushort FlagLocked = 1, FlagThread = 2, FlagHasAttributes = 4, FlagHasFolderCount = 0x10, FlagLinkChain = 0x20;
    public const int Flags = 2, Valence = 4, Id = 8, Created = 12, Modified = 16, AttrModified = 20, Accessed = 24;
    public const int Owner = 32, Group = 36, AdminFlags = 40, OwnerFlags = 41, Mode = 42, Special = 44;
    public const int FinderType = 48, FinderCreator = 52, FinderFlags = 56, TextEncoding = 80, SubfolderCount = 84;
    public const int DataFork = 88, ResourceFork = 168;
    public const byte OwnerImmutable = 0x02, OwnerCompressed = 0x20;

    public static ushort Type(ReadOnlySpan<byte> r) => ReadUInt16BigEndian(r);
    public static byte[] Thread(bool file, uint parent, string name)
    {
        var r = new byte[10 + name.Length * 2];
        WriteUInt16BigEndian(r, file ? FileThread : FolderThread); WriteUInt32BigEndian(r.AsSpan(4), parent);
        WriteUInt16BigEndian(r.AsSpan(8), (ushort)name.Length); Encoding.BigEndianUnicode.GetBytes(name, r.AsSpan(10));
        return r;
    }
    public static (uint Parent, string Name) ParseThread(ReadOnlySpan<byte> r) =>
        (ReadUInt32BigEndian(r[4..]), Keys.Utf16(r.Slice(10, ReadUInt16BigEndian(r[8..]) * 2)));
    public static uint U32(ReadOnlySpan<byte> r, int o) => ReadUInt32BigEndian(r[o..]);
    public static void U32(Span<byte> r, int o, uint v) => WriteUInt32BigEndian(r[o..], v);
    public static ushort U16(ReadOnlySpan<byte> r, int o) => ReadUInt16BigEndian(r[o..]);
    public static void U16(Span<byte> r, int o, ushort v) => WriteUInt16BigEndian(r[o..], v);
}
