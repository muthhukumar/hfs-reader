namespace Hfs.Core;

/// <summary>Result of a full structural check. Contains counts only, never names.</summary>
public sealed class CheckReport
{
    public SortedDictionary<string, long> Problems { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, long> Facts { get; } = new(StringComparer.Ordinal);
    public bool IsHealthy => Problems.Count == 0;
    internal void Bad(string what, long n = 1) => Problems[what] = Problems.GetValueOrDefault(what) + n;
    public override string ToString() => IsHealthy ? "healthy" : string.Join("; ", Problems.Select(p => $"{p.Key} x{p.Value}"));
}

public sealed partial class HfsVolume
{
    private sealed class FolderTally { public uint Valence, Subfolders, SeenItems, SeenFolders; public bool CountsFolders, HasRecord, HasThread; }

    /// <summary>Verifies every index, file location and the free-space map against each other. Reads only.</summary>
    public CheckReport Check(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var rep = new CheckReport();
            try { CheckAll(rep, progress, ct); }
            catch (Exception e) when (e is HfsException or IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException) { rep.Bad("stopped early: " + (e is HfsException ? e.Message : e.GetType().Name)); }
            return rep;
        }
    }

    private void CheckAll(CheckReport rep, IProgress<double>? progress, CancellationToken ct)
    {
        uint total = _vh.TotalBlocks;
        var used = new Allocator(new byte[((total + 7L) / 8 + 15) & ~7L], total);
        void Use(Extent e, string what)
        {
            if (e.Count == 0) return;
            if (e.Start >= total || e.Count > total - e.Start) { rep.Bad(what + ": location outside the drive"); return; }
            try { used.Set(e, true); } catch (HfsException) { rep.Bad(what + ": space claimed twice"); }
        }
        long bs = _vh.BlockSize;
        uint headBlocks = (uint)((1536 + bs - 1) / bs);
        Use(new(0, headBlocks), "volume header");
        uint tail = (uint)((TotalBytes - 1024) / bs);
        Use(new(tail, total - tail), "backup header");

        // Overflow extents, grouped by file so each can be matched with its owner.
        var overflow = new Dictionary<(uint, bool), List<(uint Start, Extent[] Ex)>>();
        CheckTree(_extents, Keys.CompareExtents, "extents index", rep, ct, null, (key, data) =>
        {
            var ex = new Extent[8]; ForkData.ReadExtents(data, ex);
            var id = (CatRec.U32(key, 4), key[2] == 0xFF);
            if (!overflow.TryGetValue(id, out var l)) overflow[id] = l = [];
            l.Add((CatRec.U32(key, 8), ex));
        });
        var claimedOverflow = new HashSet<(uint, bool)>(); long fragmented = 0;
        void UseFork(ForkData f, uint id, bool res, string what)
        {
            long have = 0; bool ended = false;
            foreach (var e in f.Extents) { if (e.Count == 0) ended = true; else if (ended) rep.Bad(what + ": gap in location list"); else { Use(e, what); have += e.Count; } }
            if (overflow.TryGetValue((id, res), out var more))
            {
                claimedOverflow.Add((id, res)); fragmented++;
                foreach (var (start, ex) in more)
                {
                    if (start != have) rep.Bad(what + ": overflow record out of place");
                    foreach (var e in ex) if (e.Count > 0) { Use(e, what); have += e.Count; }
                }
            }
            if (have != f.TotalBlocks) rep.Bad(what + ": block total is wrong");
            if (f.LogicalSize > (ulong)f.TotalBlocks * (ulong)bs) rep.Bad(what + ": size exceeds its space");
        }
        UseFork(_vh.Allocation, CatalogId.Allocation, false, "free-space map"); UseFork(_vh.ExtentsFile, CatalogId.Extents, false, "extents file");
        UseFork(_vh.Catalog, CatalogId.Catalog, false, "catalog file"); UseFork(_vh.Attributes, CatalogId.Attributes, false, "attributes file");
        UseFork(_vh.Startup, CatalogId.Startup, false, "startup file");
        if (overflow.TryGetValue((CatalogId.BadBlocks, false), out var bad)) { claimedOverflow.Add((CatalogId.BadBlocks, false)); foreach (var (_, ex) in bad) foreach (var e in ex) Use(e, "bad blocks"); }

        var folders = new Dictionary<uint, FolderTally>(); var fileThreads = new HashSet<uint>(); var files = new HashSet<uint>();
        var withAttributes = new HashSet<uint>(); var links = new Dictionary<uint, uint>(); var inodes = new Dictionary<uint, uint>();
        var threadTargets = new List<(uint Id, bool File, uint Parent, ulong NameHash)>(); var recordKeys = new Dictionary<uint, (uint Parent, ulong Hash, bool File)>();
        FolderTally Tally(uint id) { if (!folders.TryGetValue(id, out var t)) folders[id] = t = new(); return t; }
        uint fileCount = 0, folderCount = 0, maxId = 0; long hardLinks = 0, symlinks = 0, compressed = 0;
        bool binary = IsCaseSensitive;
        CheckTree(_catalog, (a, b) => Keys.CompareCatalog(a, b, binary), "catalog", rep, ct, progress, (key, d) =>
        {
            uint parent = Keys.CatalogParent(key); var name = Keys.CatalogName(key); int type = CatRec.Type(d);
            switch (type)
            {
                case CatRec.Folder when d.Length >= CatRec.FolderSize:
                {
                    uint id = CatRec.U32(d, CatRec.Id); var t = Tally(id);
                    if (t.HasRecord) rep.Bad("catalog: folder number used twice");
                    t.HasRecord = true; t.Valence = CatRec.U32(d, CatRec.Valence); t.Subfolders = CatRec.U32(d, CatRec.SubfolderCount); t.CountsFolders = (CatRec.U16(d, CatRec.Flags) & CatRec.FlagHasFolderCount) != 0;
                    recordKeys[id] = (parent, Hash(name), false); maxId = Math.Max(maxId, id); folderCount++;
                    var p = Tally(parent); p.SeenItems++; p.SeenFolders++;
                    if ((CatRec.U16(d, CatRec.Flags) & CatRec.FlagHasAttributes) != 0) withAttributes.Add(id);
                    break;
                }
                case CatRec.File when d.Length >= CatRec.FileSize:
                {
                    uint id = CatRec.U32(d, CatRec.Id);
                    if (!files.Add(id)) rep.Bad("catalog: file number used twice");
                    recordKeys[id] = (parent, Hash(name), true); maxId = Math.Max(maxId, id); fileCount++; Tally(parent).SeenItems++;
                    UseFork(ForkData.Parse(d.AsSpan(CatRec.DataFork)), id, false, "file data"); UseFork(ForkData.Parse(d.AsSpan(CatRec.ResourceFork)), id, true, "file resource data");
                    if ((CatRec.U16(d, CatRec.Mode) & 0xF000) == 0xA000) symlinks++;
                    if ((d[CatRec.OwnerFlags] & CatRec.OwnerCompressed) != 0) compressed++;
                    if ((CatRec.U16(d, CatRec.Flags) & CatRec.FlagHasAttributes) != 0) withAttributes.Add(id);
                    if (CatRec.U32(d, CatRec.FinderType) == 0x686C6E6B && CatRec.U32(d, CatRec.FinderCreator) == 0x6866732B) { hardLinks++; uint n = CatRec.U32(d, CatRec.Special); links[n] = links.GetValueOrDefault(n) + 1; }
                    if (parent == _fileLinks && _fileLinks != 0 && Keys.Utf16(name) is var s && s.StartsWith("iNode") && uint.TryParse(s.AsSpan(5), out uint num)) inodes[num] = CatRec.U32(d, CatRec.Special);
                    break;
                }
                case CatRec.FolderThread or CatRec.FileThread when d.Length >= 10:
                {
                    if (name.Length != 0) rep.Bad("catalog: malformed thread");
                    int len = CatRec.U16(d, 8) * 2; if (10 + len > d.Length) { rep.Bad("catalog: malformed thread"); break; }
                    threadTargets.Add((parent, type == CatRec.FileThread, CatRec.U32(d, 4), Hash(d.AsSpan(10, len))));
                    break;
                }
                default: rep.Bad("catalog: unknown record"); break;
            }
        });

        foreach (var (id, file, parent, hash) in threadTargets)
        {
            if (!recordKeys.TryGetValue(id, out var r) || r.File != file) rep.Bad("catalog: thread without an item");
            else if (r.Parent != parent || r.Hash != hash) rep.Bad("catalog: thread points to the wrong place");
            if (file) fileThreads.Add(id); else Tally(id).HasThread = true;
        }
        rep.Facts["files without a thread"] = files.Count(f => !fileThreads.Contains(f));
        foreach (var (id, t) in folders)
        {
            if (id == CatalogId.RootParent) continue;
            if (!t.HasRecord) { rep.Bad("catalog: items inside a missing folder"); continue; }
            if (!t.HasThread) rep.Bad("catalog: folder without a thread");
            if (t.Valence != t.SeenItems) rep.Bad("catalog: folder item count is wrong");
            if (t.CountsFolders && t.Subfolders != t.SeenFolders) rep.Bad("catalog: subfolder count is wrong");
        }
        if (fileCount != _vh.FileCount) rep.Bad("volume header: file count is wrong");
        if (folderCount - 1 != _vh.FolderCount) rep.Bad("volume header: folder count is wrong");
        if (maxId >= _vh.NextCatalogId && (_vh.AttributeBits & VolumeHeader.AttrIdsReused) == 0) rep.Bad("volume header: next file number is too low");
        foreach (var (n, count) in links) if (!inodes.TryGetValue(n, out uint expect)) rep.Bad("hard links: missing original"); else if (expect != count) rep.Bad("hard links: count is wrong");
        foreach (var o in overflow.Keys) if (!claimedOverflow.Contains(o)) rep.Bad("extents index: record without a file");

        if (_attributes != null)
        {
            var seen = new HashSet<uint>();
            CheckTree(_attributes, Keys.CompareAttributes, "attributes", rep, ct, null, (key, d) =>
            {
                uint id = Keys.AttributeFile(key), type = CatRec.U32(d, 0); seen.Add(id);
                if (id >= CatalogId.FirstUser && !recordKeys.ContainsKey(id)) rep.Bad("attributes: record without an item");
                var ex = new Extent[8];
                if (type == 0x20) ForkData.ReadExtents(d.AsSpan(24), ex); else if (type == 0x30) ForkData.ReadExtents(d.AsSpan(8), ex); else if (type != 0x10) rep.Bad("attributes: unknown record");
                foreach (var e in ex) Use(e, "attribute data");
            });
            rep.Facts["items with attributes"] = seen.Count;
            foreach (uint id in withAttributes) if (!seen.Contains(id)) rep.Facts["items flagged with attributes but having none"] = rep.Facts.GetValueOrDefault("items flagged with attributes but having none") + 1;
        }

        // Compare what the files use with what the drive's own map says.
        ct.ThrowIfCancellationRequested();
        var disk = _space; if (!IsEditable) { LoadSpace(); disk = _space; }
        long missing = 0, leaked = 0; int whole = (int)(total / 8);
        for (int i = 0; i < whole; i++)
        {
            byte a = used.Bitmap[i], b = disk.Bitmap[i]; if (a == b) continue;
            missing += System.Numerics.BitOperations.PopCount((uint)(a & ~b)); leaked += System.Numerics.BitOperations.PopCount((uint)(b & ~a));
        }
        for (uint b = (uint)whole * 8; b < total; b++) if (used.IsUsed(b) != disk.IsUsed(b)) { if (used.IsUsed(b)) missing++; else leaked++; }
        if (missing > 0) rep.Bad("free-space map: used blocks marked free", missing);
        if (leaked > 0) rep.Bad("free-space map: free blocks marked used", leaked);
        if (disk.CountFree() != _vh.FreeBlocks) rep.Bad("volume header: free block count is wrong");

        var alts = AlternateHeaders();
        if (alts.Count == 0) rep.Bad("backup header is missing");
        foreach (long at in alts)
        {
            var b = new byte[512]; _store.Read(at, b); var alt = VolumeHeader.Parse(b);
            if (alt.BlockSize != _vh.BlockSize || alt.Catalog.TotalBlocks != _vh.Catalog.TotalBlocks || alt.ExtentsFile.TotalBlocks != _vh.ExtentsFile.TotalBlocks || alt.Attributes.TotalBlocks != _vh.Attributes.TotalBlocks) rep.Bad("backup header is out of date");
        }
        rep.Facts["files"] = fileCount; rep.Facts["folders"] = folderCount - 1; rep.Facts["hard links"] = hardLinks; rep.Facts["symlinks"] = symlinks;
        rep.Facts["compressed files"] = compressed; rep.Facts["fragmented files"] = fragmented; rep.Facts["block size"] = bs;
        rep.Facts["catalog depth"] = _catalog.Depth; rep.Facts["catalog node size"] = _catalog.NodeSize; rep.Facts["catalog nodes"] = _catalog.TotalNodes;
        progress?.Report(1);
    }

    private static ulong Hash(ReadOnlySpan<byte> b) { ulong h = 14695981039346656037; foreach (byte x in b) h = (h ^ x) * 1099511628211; return h; }

    private static void CheckTree(BTree t, KeyComparer cmp, string what, CheckReport rep, CancellationToken ct, IProgress<double>? progress, Action<byte[], byte[]> onLeaf)
    {
        var seen = new bool[t.TotalNodes]; seen[0] = true; uint usedNodes = 1;
        void Mark(uint n) { if (n >= seen.Length || seen[n]) throw new HfsException(what + ": node linked twice"); seen[n] = true; usedNodes++; }
        // Map nodes.
        uint m = CatRec.U32(t.File.Read(0, 4), 0);
        while (m != 0) { Mark(m); m = CatRec.U32(t.File.Read((long)m * t.NodeSize, 4), 0); }

        long leafRecords = 0;
        if (t.Root != 0)
        {
            var level = new List<(uint Node, byte[]? Key)> { (t.Root, null) };
            for (int height = t.Depth; height >= 1; height--)
            {
                var below = new List<(uint, byte[]?)>(); uint prev = 0; byte[]? last = null;
                for (int i = 0; i < level.Count; i++)
                {
                    if ((i & 255) == 0) { ct.ThrowIfCancellationRequested(); if (height == 1) progress?.Report(0.9 * i / level.Count); }
                    var (num, expectKey) = level[i];
                    Mark(num); var n = t.ReadUncached(num);
                    if (n.Height != height || n.Kind != (height == 1 ? BNode.Leaf : BNode.Index)) rep.Bad(what + ": node at the wrong level");
                    if (n.Records.Count == 0) { rep.Bad(what + ": empty node"); continue; }
                    if (n.Prev != prev || n.Next != (i + 1 < level.Count ? level[i + 1].Node : 0)) rep.Bad(what + ": broken node links");
                    if (expectKey != null && !BTree.Key(n.Records[0]).SequenceEqual(expectKey)) { if (cmp(BTree.Key(n.Records[0]), expectKey) == 0) rep.Facts[what + ": index keys differing only in case"] = rep.Facts.GetValueOrDefault(what + ": index keys differing only in case") + 1; else rep.Bad(what + ": index key doesn't match its node"); }
                    if (height == 1 && i == 0 && num != t.FirstLeaf) rep.Bad(what + ": wrong first leaf");
                    if (height == 1 && i == level.Count - 1 && num != t.LastLeaf) rep.Bad(what + ": wrong last leaf");
                    foreach (var r in n.Records)
                    {
                        var key = BTree.Key(r).ToArray();
                        if (last != null && cmp(last, key) >= 0) rep.Bad(what + ": keys out of order");
                        last = key;
                        if (height > 1) below.Add((CatRec.U32(r, r.Length - 4), key)); else { leafRecords++; onLeaf(key, BTree.Data(r)); }
                    }
                    prev = num;
                }
                level = below;
            }
        }
        if (leafRecords != t.LeafRecords) rep.Bad(what + ": record count is wrong");
        if (t.TotalNodes - usedNodes != t.FreeNodes) rep.Bad(what + ": free node count is wrong");
        var map = t.ReadMap();
        for (int i = 0; i < map.Length; i++) if (map[i] != seen[i]) rep.Bad(what + ": node map is wrong");
    }
}
