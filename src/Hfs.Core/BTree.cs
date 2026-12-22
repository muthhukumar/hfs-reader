using static System.Buffers.Binary.BinaryPrimitives;

namespace Hfs.Core;

internal delegate int KeyComparer(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b);

/// <summary>Logical-to-physical access for a special file (one of the B-trees or the bitmap).</summary>
internal sealed class MetaFile(Store store, uint blockSize, List<Extent> extents)
{
    public List<Extent> Extents { get; } = extents;
    public long Length => Extents.Sum(e => (long)e.Count) * blockSize;
    private void Map(long offset, int length, Action<long, int, int> piece)
    {
        int done = 0; long start = 0;
        foreach (var e in Extents)
        {
            long len = (long)e.Count * blockSize;
            while (length > 0 && offset < start + len)
            {
                int n = (int)Math.Min(length, start + len - offset);
                piece((long)e.Start * blockSize + (offset - start), done, n);
                offset += n; done += n; length -= n;
            }
            if (length == 0) return;
            start += len;
        }
        throw new HfsException("The drive's file index points outside its own storage.");
    }
    public byte[] Read(long offset, int length)
    {
        var b = new byte[length];
        Map(offset, length, (at, i, n) => store.Read(at, b.AsSpan(i, n)));
        return b;
    }
    public void Write(long offset, byte[] data) => Map(offset, data.Length, (at, i, n) => store.WriteMeta(at, data.AsSpan(i, n)));
}

internal sealed class BNode
{
    public const sbyte Leaf = -1, Index = 0, Header = 1, Map = 2;
    public uint Number, Next, Prev; public sbyte Kind; public byte Height;
    public List<byte[]> Records = [];

    public static BNode Parse(uint number, ReadOnlySpan<byte> b)
    {
        var n = new BNode { Number = number, Next = ReadUInt32BigEndian(b), Prev = ReadUInt32BigEndian(b[4..]), Kind = (sbyte)b[8], Height = b[9] };
        int count = ReadUInt16BigEndian(b[10..]);
        if (14 + (count + 1) * 2 > b.Length) throw Damaged();
        n.Records.Capacity = count + 1;
        int prev = ReadUInt16BigEndian(b[(b.Length - 2)..]);
        if (prev != 14) throw Damaged();
        for (int i = 1; i <= count; i++)
        {
            int next = ReadUInt16BigEndian(b[(b.Length - 2 - i * 2)..]);
            if (next <= prev || next > b.Length - 2 * (count + 1)) throw Damaged();
            n.Records.Add(b[prev..next].ToArray()); prev = next;
        }
        if (n.Kind is Leaf or Index)
            foreach (var r in n.Records)
                if (r.Length < 2 || KeyLength(r) > r.Length) throw Damaged();
        return n;
    }
    public static HfsException Damaged() => new("Part of the drive's file index is damaged. Run First Aid on a Mac.");
    public static int KeyLength(ReadOnlySpan<byte> r) => 2 + ReadUInt16BigEndian(r);
    public int UsedBytes => 14 + 2 + Records.Sum(r => r.Length + 2);
    public byte[] ToBytes(int size)
    {
        var b = new byte[size];
        WriteUInt32BigEndian(b, Next); WriteUInt32BigEndian(b.AsSpan(4), Prev); b[8] = (byte)Kind; b[9] = Height;
        WriteUInt16BigEndian(b.AsSpan(10), (ushort)Records.Count);
        int at = 14;
        for (int i = 0; i < Records.Count; i++)
        {
            WriteUInt16BigEndian(b.AsSpan(size - 2 - i * 2), (ushort)at);
            Records[i].CopyTo(b, at); at += Records[i].Length;
        }
        WriteUInt16BigEndian(b.AsSpan(size - 2 - Records.Count * 2), (ushort)at);
        return b;
    }
}

internal sealed class BTree
{
    private readonly KeyComparer _cmp;
    private readonly byte[] _headerNode;
    private readonly Dictionary<uint, BNode> _cache = [];
    private readonly Queue<uint> _cacheOrder = new();
    private const int CacheLimit = 1024;
    public MetaFile File { get; }
    public int NodeSize { get; }
    public ushort Depth { get; private set; }
    public uint Root { get; private set; }
    public uint LeafRecords { get; private set; }
    public uint FirstLeaf { get; private set; }
    public uint LastLeaf { get; private set; }
    public uint TotalNodes { get; private set; }
    public uint FreeNodes { get; private set; }
    public int MaxKeyLength { get; }
    public byte KeyCompareType { get; }
    public uint AttributeBits { get; }
    /// <summary>Called when the tree needs room. Must add space to <see cref="File"/>.</summary>
    public Action<BTree>? Grow;

    public BTree(MetaFile file, KeyComparer cmp)
    {
        File = file; _cmp = cmp;
        var h = file.Read(0, 512);
        NodeSize = ReadUInt16BigEndian(h.AsSpan(32));
        if (NodeSize is < 512 or > 32768 || (NodeSize & (NodeSize - 1)) != 0 || (sbyte)h[8] != BNode.Header) throw BNode.Damaged();
        _headerNode = file.Read(0, NodeSize); h = _headerNode;
        Depth = ReadUInt16BigEndian(h.AsSpan(14)); Root = ReadUInt32BigEndian(h.AsSpan(16)); LeafRecords = ReadUInt32BigEndian(h.AsSpan(20));
        FirstLeaf = ReadUInt32BigEndian(h.AsSpan(24)); LastLeaf = ReadUInt32BigEndian(h.AsSpan(28));
        MaxKeyLength = ReadUInt16BigEndian(h.AsSpan(34)); TotalNodes = ReadUInt32BigEndian(h.AsSpan(36)); FreeNodes = ReadUInt32BigEndian(h.AsSpan(40));
        KeyCompareType = h[51]; AttributeBits = ReadUInt32BigEndian(h.AsSpan(52));
        if (Depth > 16 || (long)TotalNodes * NodeSize > file.Length || Root >= Math.Max(1, TotalNodes)) throw BNode.Damaged();
    }

    private void WriteHeader()
    {
        var h = _headerNode;
        WriteUInt16BigEndian(h.AsSpan(14), Depth); WriteUInt32BigEndian(h.AsSpan(16), Root); WriteUInt32BigEndian(h.AsSpan(20), LeafRecords);
        WriteUInt32BigEndian(h.AsSpan(24), FirstLeaf); WriteUInt32BigEndian(h.AsSpan(28), LastLeaf);
        WriteUInt32BigEndian(h.AsSpan(36), TotalNodes); WriteUInt32BigEndian(h.AsSpan(40), FreeNodes);
        File.Write(0, h);
    }

    public BNode Node(uint n)
    {
        if (_cache.TryGetValue(n, out var node)) return node;
        if (n == 0 || n >= TotalNodes) throw BNode.Damaged();
        node = BNode.Parse(n, File.Read((long)n * NodeSize, NodeSize));
        Remember(node);
        return node;
    }
    private void Remember(BNode node)
    {
        if (_cache.TryAdd(node.Number, node))
        {
            _cacheOrder.Enqueue(node.Number);
            if (_cacheOrder.Count > CacheLimit) _cache.Remove(_cacheOrder.Dequeue());
        }
        else _cache[node.Number] = node;
    }
    public BNode ReadUncached(uint n) => BNode.Parse(n, File.Read((long)n * NodeSize, NodeSize));

    public static ReadOnlySpan<byte> Key(byte[] rec) => rec.AsSpan(0, BNode.KeyLength(rec));
    public static byte[] Data(byte[] rec) => rec[BNode.KeyLength(rec)..];
    private static uint Child(byte[] rec) => ReadUInt32BigEndian(rec.AsSpan(rec.Length - 4));

    /// <summary>Index of the last record with key &lt;= target, or -1.</summary>
    private int Floor(BNode node, ReadOnlySpan<byte> key, out bool exact)
    {
        int lo = 0, hi = node.Records.Count - 1, best = -1; exact = false;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2, c = _cmp(Key(node.Records[mid]), key);
            if (c == 0) { exact = true; return mid; }
            if (c < 0) { best = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return best;
    }

    private (BNode Leaf, int Index, bool Exact)? Locate(ReadOnlySpan<byte> key)
    {
        if (Root == 0) return null;
        var node = Node(Root); int height = Depth;
        while (true)
        {
            if (node.Height != height) throw BNode.Damaged();
            int i = Floor(node, key, out bool exact);
            if (node.Kind == BNode.Leaf) return (node, i, exact);
            if (node.Kind != BNode.Index || node.Records.Count == 0 || height <= 1) throw BNode.Damaged();
            node = Node(Child(node.Records[Math.Max(i, 0)])); height--;
        }
    }

    public byte[]? Find(ReadOnlySpan<byte> key, out byte[]? storedKey)
    {
        storedKey = null;
        if (Locate(key) is not { Exact: true } hit) return null;
        var r = hit.Leaf.Records[hit.Index];
        storedKey = Key(r).ToArray();
        return Data(r);
    }
    public byte[]? Find(ReadOnlySpan<byte> key) => Find(key, out _);

    /// <summary>Whole records in key order, starting at the first key &gt;= the given one.</summary>
    public IEnumerable<byte[]> From(byte[] key)
    {
        if (Locate(key) is not { } hit) yield break;
        var node = hit.Leaf; int i = hit.Exact ? hit.Index : hit.Index + 1; uint guard = 0;
        while (true)
        {
            for (; i < node.Records.Count; i++) yield return node.Records[i];
            if (node.Next == 0) yield break;
            if (++guard > TotalNodes) throw BNode.Damaged();
            node = Node(node.Next); i = 0;
            if (node.Kind != BNode.Leaf) throw BNode.Damaged();
        }
    }

    // ---- modification ----

    private void Save(BNode n) { File.Write((long)n.Number * NodeSize, n.ToBytes(NodeSize)); Remember(n); }

    private IEnumerable<(uint Node, int Offset, int Bits)> MapSegments()
    {
        var b = _headerNode; uint n = 0; int rec = 2;
        while (true)
        {
            int start = ReadUInt16BigEndian(b.AsSpan(NodeSize - 2 - rec * 2)), end = ReadUInt16BigEndian(b.AsSpan(NodeSize - 4 - rec * 2));
            if (start < 14 || end <= start || end > NodeSize) throw BNode.Damaged();
            yield return (n, start, (end - start) * 8);
            n = ReadUInt32BigEndian(b);
            if (n == 0) yield break;
            if (n >= TotalNodes) throw BNode.Damaged();
            b = File.Read((long)n * NodeSize, NodeSize); rec = 0;
        }
    }
    private byte[] MapBytes(uint n) => n == 0 ? _headerNode : File.Read((long)n * NodeSize, NodeSize);

    public bool[] ReadMap()
    {
        var used = new bool[TotalNodes]; long at = 0;
        foreach (var (n, off, bits) in MapSegments())
        {
            var b = MapBytes(n);
            for (int i = 0; i < bits && at < TotalNodes; i++, at++) used[at] = (b[off + i / 8] & (0x80 >> (i % 8))) != 0;
        }
        if (at < TotalNodes) throw BNode.Damaged();
        return used;
    }

    private void SetMapBit(uint node, bool used)
    {
        long at = 0;
        foreach (var (n, off, bits) in MapSegments())
        {
            if (node < at + bits)
            {
                int i = (int)(node - at); var b = MapBytes(n); byte mask = (byte)(0x80 >> (i % 8));
                if (((b[off + i / 8] & mask) != 0) == used) throw BNode.Damaged();
                b[off + i / 8] ^= mask;
                File.Write((long)n * NodeSize, b);
                return;
            }
            at += bits;
        }
        throw BNode.Damaged();
    }

    private uint AllocateNode()
    {
        long at = 0;
        foreach (var (n, off, bits) in MapSegments())
        {
            var b = MapBytes(n);
            for (int i = 0; i < bits / 8; i++)
            {
                if (b[off + i] == 0xFF) continue;
                for (int bit = 0; bit < 8; bit++)
                {
                    long node = at + i * 8 + bit;
                    if (node >= TotalNodes) break;
                    if ((b[off + i] & (0x80 >> bit)) != 0) continue;
                    b[off + i] |= (byte)(0x80 >> bit);
                    File.Write((long)n * NodeSize, b);
                    FreeNodes--;
                    return (uint)node;
                }
            }
            at += bits;
        }
        throw BNode.Damaged();
    }

    private void FreeNode(uint n)
    {
        SetMapBit(n, false); FreeNodes++;
        File.Write((long)n * NodeSize, new byte[NodeSize]); // macOS expects unused nodes to be zeroed
        _cache.Remove(n);
    }

    private void EnsureFree()
    {
        // Worst case for one insert: a split at every level plus a new root.
        while (FreeNodes < Depth + 2u)
        {
            if (Grow is null) throw new HfsException("The drive's file index is full.");
            uint before = TotalNodes;
            Grow(this);
            TotalNodes = checked((uint)(File.Length / NodeSize));
            if (TotalNodes <= before) throw new HfsException("The drive's file index couldn't be enlarged.");
            FreeNodes += TotalNodes - before;
            uint next = before;
            while (true)
            {
                long capacity = 0; uint last = 0;
                foreach (var (n, _, bits) in MapSegments()) { capacity += bits; last = n; }
                if (capacity >= TotalNodes) break;
                var map = new BNode { Number = next, Prev = last, Kind = BNode.Map, Records = [new byte[(NodeSize - 14 - 6) & ~3]] };
                File.Write((long)next * NodeSize, map.ToBytes(NodeSize));
                var lb = MapBytes(last); WriteUInt32BigEndian(lb, next); File.Write((long)last * NodeSize, lb);
                SetMapBit(next, true); FreeNodes--; next++;
            }
            WriteHeader();
        }
    }

    private static byte[] IndexRecord(ReadOnlySpan<byte> key, uint child)
    {
        var r = new byte[key.Length + 4]; key.CopyTo(r); WriteUInt32BigEndian(r.AsSpan(key.Length), child); return r;
    }

    public void Insert(byte[] key, byte[] data)
    {
        EnsureFree();
        var rec = new byte[key.Length + data.Length + (data.Length & 1)];
        key.CopyTo(rec, 0); data.CopyTo(rec, key.Length);
        if (rec.Length + 2 > (NodeSize - 16) / 2) throw new HfsException("That item's index entry is too large for this drive.");
        if (Root == 0)
        {
            uint n = AllocateNode();
            Save(new BNode { Number = n, Kind = BNode.Leaf, Height = 1, Records = [rec] });
            Root = FirstLeaf = LastLeaf = n; Depth = 1;
        }
        else
        {
            var split = InsertAt(Node(Root), rec);
            if (split != null)
            {
                uint n = AllocateNode();
                Depth++;
                Save(new BNode { Number = n, Kind = BNode.Index, Height = (byte)Depth, Records = [IndexRecord(Key(Node(Root).Records[0]), Root), .. split] });
                Root = n;
            }
        }
        LeafRecords++;
        WriteHeader();
    }

    /// <summary>Returns index records for any new right-hand siblings of <paramref name="node"/>.</summary>
    private List<byte[]>? InsertAt(BNode node, byte[] rec)
    {
        int i = Floor(node, Key(rec), out bool exact);
        if (node.Kind == BNode.Leaf)
        {
            if (exact) throw new HfsException("An item with that name already exists.");
            node.Records.Insert(i + 1, rec);
            return SaveSplitting(node, i + 1);
        }
        i = Math.Max(i, 0);
        var child = Node(Child(node.Records[i]));
        if (child.Height != node.Height - 1) throw BNode.Damaged();
        var split = InsertAt(child, rec);
        return FixParent(node, i, child, split);
    }

    private List<byte[]>? FixParent(BNode node, int i, BNode child, List<byte[]>? split)
    {
        bool changed = false;
        if (!Key(node.Records[i]).SequenceEqual(Key(child.Records[0]))) { node.Records[i] = IndexRecord(Key(child.Records[0]), child.Number); changed = true; }
        if (split != null) { node.Records.InsertRange(i + 1, split); changed = true; }
        return changed ? SaveSplitting(node, i + 1) : null;
    }

    private List<byte[]>? SaveSplitting(BNode node, int touched)
    {
        if (node.UsedBytes <= NodeSize) { Save(node); return null; }
        var made = new List<byte[]>(); var cur = node;
        while (cur.UsedBytes > NodeSize)
        {
            // Appending at the very end is the common case (new folders of files), so keep the left node full.
            bool append = cur.Next == 0 && touched >= cur.Records.Count - 1;
            int keep, size = 16; int target = append ? NodeSize : (cur.UsedBytes + 16) / 2;
            for (keep = 0; keep < cur.Records.Count - 1; keep++)
            {
                int s = cur.Records[keep].Length + 2;
                if (size + s > NodeSize || (size >= target && keep > 0)) break;
                size += s;
            }
            var right = new BNode { Number = AllocateNode(), Kind = cur.Kind, Height = cur.Height, Prev = cur.Number, Next = cur.Next, Records = cur.Records.GetRange(keep, cur.Records.Count - keep) };
            cur.Records.RemoveRange(keep, cur.Records.Count - keep);
            if (cur.Next != 0) { var nn = Node(cur.Next); nn.Prev = right.Number; Save(nn); }
            else if (cur.Kind == BNode.Leaf) LastLeaf = right.Number;
            cur.Next = right.Number;
            Save(cur);
            made.Add(IndexRecord(Key(right.Records[0]), right.Number));
            touched -= keep; cur = right;
        }
        Save(cur);
        return made;
    }

    public void Delete(ReadOnlySpan<byte> key)
    {
        EnsureFree(); // replacing an index key with a longer one can split a parent
        if (Root == 0) throw new HfsException("The item no longer exists.");
        var root = Node(Root);
        var split = DeleteAt(root, key);
        LeafRecords--;
        if (split != null)
        {
            uint n = AllocateNode(); Depth++;
            Save(new BNode { Number = n, Kind = BNode.Index, Height = (byte)Depth, Records = [IndexRecord(Key(root.Records[0]), Root), .. split] });
            Root = n;
        }
        else if (root.Records.Count == 0)
        {
            FreeNode(Root); Root = FirstLeaf = LastLeaf = 0; Depth = 0;
        }
        else
        {
            while (root.Kind == BNode.Index && root.Records.Count == 1)
            {
                uint child = Child(root.Records[0]);
                FreeNode(Root); Root = child; Depth--; root = Node(Root);
            }
        }
        WriteHeader();
    }

    private List<byte[]>? DeleteAt(BNode node, ReadOnlySpan<byte> key)
    {
        int i = Floor(node, key, out bool exact);
        if (node.Kind == BNode.Leaf)
        {
            if (!exact) throw new HfsException("The item no longer exists.");
            node.Records.RemoveAt(i);
            if (node.Records.Count > 0) Save(node);
            return null;
        }
        if (i < 0) throw new HfsException("The item no longer exists.");
        var child = Node(Child(node.Records[i]));
        if (child.Height != node.Height - 1) throw BNode.Damaged();
        var split = DeleteAt(child, key);
        if (child.Records.Count > 0) return FixParent(node, i, child, split);

        if (child.Prev != 0) { var p = Node(child.Prev); p.Next = child.Next; Save(p); } else if (child.Kind == BNode.Leaf) FirstLeaf = child.Next;
        if (child.Next != 0) { var n = Node(child.Next); n.Prev = child.Prev; Save(n); } else if (child.Kind == BNode.Leaf) LastLeaf = child.Prev;
        FreeNode(child.Number);
        node.Records.RemoveAt(i);
        if (node.Records.Count > 0) Save(node);
        return null;
    }

    /// <summary>Replaces a record's data, keeping its key.</summary>
    public void Update(byte[] key, byte[] data)
    {
        if (Locate(key) is not { Exact: true } hit) throw new HfsException("The item no longer exists.");
        var old = hit.Leaf.Records[hit.Index]; int kl = BNode.KeyLength(old);
        if (old.Length - kl == data.Length)
        {
            var r = (byte[])old.Clone(); data.CopyTo(r, kl); hit.Leaf.Records[hit.Index] = r; Save(hit.Leaf);
        }
        else { var k = old[..kl]; Delete(k); Insert(k, data); }
    }
}
