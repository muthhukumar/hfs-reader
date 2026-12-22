using System.Buffers.Binary;
using Hfs.Core;

namespace ImageGen;

public sealed record FormatOptions(string Name = "Test Drive", uint BlockSize = 4096, int CatalogNodeSize = 8192, int JournalBytes = 1 << 20,
    bool CaseSensitive = false, bool Journaled = true, int CatalogBytes = 1 << 18, int AttributesBytes = 1 << 17, int ExtentsBytes = 1 << 16, uint ClumpBytes = 1 << 16, bool BigEndianJournal = false);

/// <summary>Creates empty HFS+ volumes for testing. Deliberately not part of the app.</summary>
public static class HfsFormatter
{
    public static void Format(IBlockDevice dev, FormatOptions? options = null)
    {
        var o = options ?? new(); uint bs = o.BlockSize, total = (uint)(dev.Length / bs), next = (1536 + bs - 1) / bs, now = HfsDate.Now;
        Extent Take(long bytes) { uint n = (uint)((bytes + bs - 1) / bs); var e = new Extent(next, n); next += n; return e; }
        long At(Extent e) => (long)e.Start * bs;
        void Zero(Extent e) => dev.Write(At(e), new byte[e.Count * bs]);
        ForkData Fork(Extent e, uint clump) { var f = new ForkData { LogicalSize = (ulong)e.Count * bs, TotalBlocks = e.Count, ClumpSize = clump }; f.Extents[0] = e; return f; }

        var bitmap = Take((total + 7) / 8); var jib = Take(bs); var journal = Take(o.JournalBytes);
        var extents = Take(o.ExtentsBytes); var attrs = Take(o.AttributesBytes); var catalog = Take(o.CatalogBytes);
        foreach (var e in new[] { bitmap, jib, extents, attrs, catalog }) Zero(e);
        Zero(journal);

        if (o.Journaled)
        {
            var j = new byte[bs]; BinaryPrimitives.WriteUInt32BigEndian(j, 1);
            BinaryPrimitives.WriteInt64BigEndian(j.AsSpan(36), At(journal)); BinaryPrimitives.WriteInt64BigEndian(j.AsSpan(44), journal.Count * (long)bs);
            dev.Write(At(jib), j);
            var h = new byte[512];
            void P32(int at, uint v) { if (o.BigEndianJournal) BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(at), v); else BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(at), v); }
            void P64(int at, long v) { if (o.BigEndianJournal) BinaryPrimitives.WriteInt64BigEndian(h.AsSpan(at), v); else BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(at), v); }
            P32(0, 0x4A4E4C78); P32(4, 0x12345678); P64(8, 512); P64(16, 512); P64(24, journal.Count * (long)bs); P32(32, 4096); P32(40, 512); P32(44, 1);
            P32(36, Journal.Checksum(h.AsSpan(0, 44)));
            dev.Write(At(journal), h);
        }

        void Tree(Extent where, int nodeSize, ushort maxKey, uint bits, byte compare, List<byte[]> records)
        {
            uint nodes = (uint)(where.Count * (long)bs / nodeSize), used = records.Count > 0 ? 2u : 1u;
            var hr = new byte[106]; var map = new byte[nodeSize - 14 - 106 - 128 - 8];
            BinaryPrimitives.WriteUInt16BigEndian(hr, (ushort)(used - 1)); CatRec.U32(hr, 2, used - 1); CatRec.U32(hr, 6, (uint)records.Count);
            CatRec.U32(hr, 10, used - 1); CatRec.U32(hr, 14, used - 1); CatRec.U16(hr, 18, (ushort)nodeSize); CatRec.U16(hr, 20, maxKey);
            CatRec.U32(hr, 22, nodes); CatRec.U32(hr, 26, nodes - used); CatRec.U32(hr, 32, o.ClumpBytes); hr[37] = compare; CatRec.U32(hr, 38, bits);
            for (int i = 0; i < used; i++) map[0] |= (byte)(0x80 >> i);
            if (nodes > map.Length * 8) throw new ArgumentException("tree too large for the formatter");
            dev.Write(At(where), new BNode { Kind = BNode.Header, Records = [hr, new byte[128], map] }.ToBytes(nodeSize));
            if (used == 2) dev.Write(At(where) + nodeSize, new BNode { Kind = BNode.Leaf, Height = 1, Records = records }.ToBytes(nodeSize));
        }
        static byte[] Rec(byte[] key, byte[] data) => [.. key, .. data];
        byte[] Item(bool file, uint id, ushort mode)
        {
            var r = new byte[file ? CatRec.FileSize : CatRec.FolderSize]; CatRec.U16(r, 0, file ? CatRec.File : CatRec.Folder); CatRec.U16(r, CatRec.Flags, file ? CatRec.FlagThread : o.CaseSensitive ? CatRec.FlagHasFolderCount : (ushort)0);
            CatRec.U32(r, CatRec.Id, id); for (int d = 12; d <= 24; d += 4) CatRec.U32(r, d, now);
            CatRec.U32(r, CatRec.Owner, 501); CatRec.U32(r, CatRec.Group, 20); CatRec.U16(r, CatRec.Mode, mode); return r;
        }
        var cat = new List<byte[]>();
        var root = Item(false, 2, 0x41ED); CatRec.U32(root, CatRec.Valence, o.Journaled ? 2u : 0u);
        cat.Add(Rec(Keys.Catalog(1, o.Name), root)); cat.Add(Rec(Keys.Catalog(2, ""), CatRec.Thread(false, 1, o.Name)));
        if (o.Journaled)
        {
            var a = Item(true, 16, 0x8000); var fa = Fork(journal, 0); fa.Write(a.AsSpan(CatRec.DataFork));
            var b = Item(true, 17, 0x8000); var fb = Fork(jib, 0); fb.Write(b.AsSpan(CatRec.DataFork));
            cat.Add(Rec(Keys.Catalog(2, ".journal"), a)); cat.Add(Rec(Keys.Catalog(2, ".journal_info_block"), b));
            cat.Add(Rec(Keys.Catalog(16, ""), CatRec.Thread(true, 2, ".journal"))); cat.Add(Rec(Keys.Catalog(17, ""), CatRec.Thread(true, 2, ".journal_info_block")));
        }
        Tree(extents, 4096, 10, 2, 0, []); Tree(attrs, 8192, 266, 6, 0, []); Tree(catalog, o.CatalogNodeSize, 516, 6, o.CaseSensitive ? (byte)0xBC : (byte)0xCF, cat);

        uint tail = (uint)((total * (long)bs - 1024) / bs);
        var space = new Allocator(new byte[((total + 7L) / 8 + 15) & ~7L], total);
        space.Set(new(0, next), true); space.Set(new(tail, total - tail), true);
        dev.Write(At(bitmap), space.Bitmap.AsSpan(0, (int)((total + 7) / 8)));

        var vh = new byte[512];
        CatRec.U16(vh, 0, o.CaseSensitive ? (ushort)0x4858 : (ushort)0x482B); CatRec.U16(vh, 2, o.CaseSensitive ? (ushort)5 : (ushort)4);
        CatRec.U32(vh, 4, VolumeHeader.AttrUnmounted | (o.Journaled ? VolumeHeader.AttrJournaled : 0)); CatRec.U32(vh, 8, o.Journaled ? VolumeHeader.MountedJournaled : 0x31302E30u);
        CatRec.U32(vh, 12, jib.Start); CatRec.U32(vh, 16, now); CatRec.U32(vh, 20, now); CatRec.U32(vh, 28, now); CatRec.U32(vh, 32, o.Journaled ? 2u : 0u);
        CatRec.U32(vh, 40, bs); CatRec.U32(vh, 44, total); CatRec.U32(vh, 48, (uint)space.CountFree()); CatRec.U32(vh, 52, next); CatRec.U32(vh, 56, o.ClumpBytes); CatRec.U32(vh, 60, o.ClumpBytes); CatRec.U32(vh, 64, 18);
        CatRec.U32(vh, 76, 1);
        var v = VolumeHeader.Parse(vh);
        v.Allocation = Fork(bitmap, o.ClumpBytes); v.ExtentsFile = Fork(extents, o.ClumpBytes); v.Catalog = Fork(catalog, o.ClumpBytes); v.Attributes = Fork(attrs, o.ClumpBytes);
        if (!o.Journaled) { space.Set(jib, false); space.Set(journal, false); dev.Write(At(bitmap), space.Bitmap.AsSpan(0, (int)((total + 7) / 8))); v.FreeBlocks = (uint)space.CountFree(); }
        dev.Write(1024, v.ToBytes()); dev.Write(dev.Length - 1024, v.ToBytes());
    }
}
