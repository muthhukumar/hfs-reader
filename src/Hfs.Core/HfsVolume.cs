using static System.Buffers.Binary.BinaryPrimitives;

namespace Hfs.Core;

public enum EntryKind { File, Folder, Symlink }

/// <summary>One file or folder as shown to the user.</summary>
public sealed record HfsEntry
{
    public required uint Id { get; init; }
    public required uint ParentId { get; init; }
    /// <summary>Exact name stored on the drive.</summary>
    public required string DiskName { get; init; }
    public required EntryKind Kind { get; init; }
    public long Size { get; init; }
    public int ItemCount { get; init; }
    public DateTime? Created { get; init; }
    public DateTime? Modified { get; init; }
    public bool IsHidden { get; init; }
    public bool IsLocked { get; init; }
    public bool IsHardLink { get; init; }
    public bool IsCompressed { get; init; }
    /// <summary>Record that holds the content; differs from <see cref="Id"/> for hard links.</summary>
    public uint ContentId { get; init; }
    internal ForkData? Data { get; init; }
    internal ForkData? Resource { get; init; }
    public string Name => HfsText.ToDisplay(DiskName);
    public bool IsFolder => Kind == EntryKind.Folder;
}

public sealed partial class HfsVolume : IDisposable
{
    internal const string FileLinkFolder = "\0\0\0\0HFS+ Private Data", DirLinkFolder = ".HFS+ Private Directory Data\r";
    private readonly object _sync = new();
    private readonly Store _store;
    private VolumeHeader _vh = null!;
    private BTree _extents = null!, _catalog = null!;
    private BTree? _attributes;
    private uint _fileLinks, _dirLinks;
    private bool _disposed;

    public string Name { get; private set; } = "";
    public bool IsCaseSensitive { get; private set; }
    public long BlockSize => _vh.BlockSize;
    public long TotalBytes => (long)_vh.TotalBlocks * _vh.BlockSize;
    public long FreeBytes => (long)_vh.FreeBlocks * _vh.BlockSize;
    public long UsedBytes => TotalBytes - FreeBytes;
    public uint FileCount => _vh.FileCount;
    public uint FolderCount => _vh.FolderCount;
    public bool IsJournaled => (_vh.AttributeBits & VolumeHeader.AttrJournaled) != 0;
    public bool CleanlyEjected => (_vh.AttributeBits & VolumeHeader.AttrUnmounted) != 0;
    /// <summary>True when changes left in the journal were recovered in memory.</summary>
    public bool RecoveredJournal { get; private set; }
    /// <summary>Why this volume can't be edited, or null if it can.</summary>
    public string? EditBlocker { get; private set; }

    private HfsVolume(IBlockDevice dev) => _store = new Store(dev);

    /// <summary>Opens a volume read-only. Nothing is written until <see cref="EnableEditing"/>.</summary>
    public static HfsVolume Open(IBlockDevice device)
    {
        try
        {
            var head = new byte[4096];
            if (device.Length < 1 << 16) throw new HfsException("This isn't a Mac OS Extended (HFS+) volume.");
            device.Read(0, head);
            string? blocker = null;
            if (ReadUInt16BigEndian(head.AsSpan(1024)) == 0x4244 && ReadUInt16BigEndian(head.AsSpan(1024 + 124)) == 0x482B)
            {
                // HFS+ inside an old-style HFS wrapper.
                long abSize = ReadUInt32BigEndian(head.AsSpan(1024 + 20)), first = ReadUInt16BigEndian(head.AsSpan(1024 + 28));
                long start = first * 512 + ReadUInt16BigEndian(head.AsSpan(1024 + 126)) * abSize, len = ReadUInt16BigEndian(head.AsSpan(1024 + 128)) * abSize;
                if (len <= 0 || start + len > device.Length) throw BNode.Damaged();
                device = new SubDevice(device, start, len, false);
                device.Read(0, head);
                blocker = "This drive uses an older layout that this app only reads.";
            }
            if (!VolumeHeader.HasSignature(head.AsSpan(1024)))
                throw new HfsException(Identify(head) ?? "This isn't a Mac OS Extended (HFS+) volume.");
            var v = new HfsVolume(device) { EditBlocker = blocker };
            v.Load(true);
            return v;
        }
        catch (Exception e) { device.Dispose(); if (IsBadData(e)) throw BNode.Damaged(); throw; }
    }

    /// <summary>Names a known but unsupported format, or returns null.</summary>
    public static string? Identify(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 36 && head.Slice(32, 4).SequenceEqual("NXSB"u8)) return "This drive uses APFS, the newer Mac format. This app opens Mac OS Extended (HFS+) drives only.";
        if (head.Length >= 90 && head.Slice(88, 2).SequenceEqual("CS"u8)) return "This drive is encrypted or part of a CoreStorage set, which this app can't open.";
        if (head.Length >= 1026 && head.Slice(1024, 2).SequenceEqual("BD"u8)) return "This drive uses the original HFS format from before 1998, which this app can't open.";
        return null;
    }

    private long At(uint block) => (long)block * _vh.BlockSize;

    private void Load(bool first)
    {
        var b = new byte[VolumeHeader.Size];
        _store.Read(VolumeHeader.Offset, b);
        _vh = VolumeHeader.Parse(b);
        uint bs = _vh.BlockSize;
        if (_vh.Version is not (4 or 5) || bs < 512 || bs > 1 << 24 || (bs & (bs - 1)) != 0 || _vh.TotalBlocks == 0 || (long)_vh.TotalBlocks * bs > _store.Device.Length + bs || _vh.FreeBlocks > _vh.TotalBlocks)
            throw new HfsException("The drive's volume header is damaged. Run First Aid on a Mac.");
        if (first && IsJournaled)
        {
            try
            {
                var j = Journal.Open(_store.Device, At(_vh.JournalInfoBlock));
                if (!j.IsClean)
                {
                    // Another system may have changed the volume without using the journal; its contents are then stale.
                    if (_vh.LastMountedVersion != VolumeHeader.MountedJournaled) EditBlocker ??= "Another system changed this drive without updating its journal. Connect it to a Mac once first.";
                    else
                    {
                        foreach (var (off, data) in j.ReadPending()) _store.AddRecovered(off, data);
                        RecoveredJournal = _store.HasRecovered;
                        _store.Read(VolumeHeader.Offset, b); _vh = VolumeHeader.Parse(b);
                    }
                }
            }
            catch (HfsException e) { EditBlocker ??= e.Message; }
        }
        OpenTrees();
        if (Find(CatalogId.Root, "") is not { } thread || CatRec.Type(thread) != CatRec.FolderThread) throw BNode.Damaged();
        Name = HfsText.ToDisplay(CatRec.ParseThread(thread).Name);
        _fileLinks = Find(CatalogId.Root, FileLinkFolder) is { } f && CatRec.Type(f) == CatRec.Folder ? CatRec.U32(f, CatRec.Id) : 0;
        _dirLinks = Find(CatalogId.Root, DirLinkFolder) is { } d && CatRec.Type(d) == CatRec.Folder ? CatRec.U32(d, CatRec.Id) : 0;
        if (first)
        {
            if (!IsJournaled) EditBlocker ??= "Journaling is off on this drive, so it can't be edited safely.";
            if ((_vh.AttributeBits & VolumeHeader.AttrSoftLock) != 0) EditBlocker ??= "This drive is locked by software.";
            if ((_vh.AttributeBits & VolumeHeader.AttrInconsistent) != 0) EditBlocker ??= "A Mac marked this drive as needing repair. Run First Aid on a Mac first.";
            if ((_vh.AttributeBits & VolumeHeader.AttrIdsReused) != 0) EditBlocker ??= "This drive has used up its file numbers, so this app can only read it.";
            if ((_catalog.AttributeBits & 6) != 6) EditBlocker ??= "This drive uses an older index layout that this app only reads.";
        }
    }

    private void OpenTrees()
    {
        MetaFile Meta(ForkData f, uint id) => new(_store, _vh.BlockSize, ForkExtents(f, id, false));
        _extents = new BTree(new MetaFile(_store, _vh.BlockSize, Inline(_vh.ExtentsFile)), Keys.CompareExtents) { Grow = t => GrowTree(t, _vh.ExtentsFile, CatalogId.Extents) };
        var file = Meta(_vh.Catalog, CatalogId.Catalog);
        IsCaseSensitive = _vh.IsHfsx && file.Read(0, 64)[51] == 0xBC;
        bool binary = IsCaseSensitive;
        _catalog = new BTree(file, (a, b) => Keys.CompareCatalog(a, b, binary)) { Grow = t => GrowTree(t, _vh.Catalog, CatalogId.Catalog) };
        _attributes = _vh.Attributes.TotalBlocks == 0 ? null : new BTree(Meta(_vh.Attributes, CatalogId.Attributes), Keys.CompareAttributes) { Grow = t => GrowTree(t, _vh.Attributes, CatalogId.Attributes) };
    }

    private static List<Extent> Inline(ForkData f) => f.Extents.TakeWhile(e => e.Count > 0).ToList();

    internal List<Extent> ForkExtents(ForkData f, uint fileId, bool resource)
    {
        var list = Inline(f); long have = list.Sum(e => (long)e.Count);
        while (have < f.TotalBlocks)
        {
            var rec = _extents.Find(Keys.Extents(fileId, resource, (uint)have)) ?? throw new HfsException("Part of this file's location is missing from the drive's index.");
            var more = new Extent[8]; ForkData.ReadExtents(rec, more);
            long before = have;
            foreach (var e in more.TakeWhile(e => e.Count > 0)) { list.Add(e); have += e.Count; }
            if (have == before) throw BNode.Damaged();
        }
        foreach (var e in list) if (e.Start >= _vh.TotalBlocks || e.Count > _vh.TotalBlocks - e.Start) throw BNode.Damaged();
        return list;
    }

    private byte[]? Find(uint parent, string diskName) => _catalog.Find(Keys.Catalog(parent, diskName));

    private (uint Parent, string Name, byte[] Record)? ById(uint id)
    {
        if (Find(id, "") is not { } t || CatRec.Type(t) is not (CatRec.FolderThread or CatRec.FileThread)) return null;
        var (parent, name) = CatRec.ParseThread(t);
        return Find(parent, name) is { } r ? (parent, name, r) : null;
    }

    // ---- reading ----

    private HfsEntry ToEntry(uint parent, string name, byte[] r)
    {
        bool folder = CatRec.Type(r) == CatRec.Folder;
        uint id = CatRec.U32(r, CatRec.Id), type = CatRec.U32(r, CatRec.FinderType), creator = CatRec.U32(r, CatRec.FinderCreator);
        bool link = false; uint contentId = id; var src = r;
        if (!folder && type == 0x686C6E6B && creator == 0x6866732B && _fileLinks != 0)
        {
            link = true;
            if (Find(_fileLinks, "iNode" + CatRec.U32(r, CatRec.Special)) is { } inode && CatRec.Type(inode) == CatRec.File) { src = inode; contentId = CatRec.U32(inode, CatRec.Id); }
        }
        else if (!folder && type == 0x66647270 && creator == 0x4D414353 && _dirLinks != 0 && (CatRec.U16(r, CatRec.Flags) & CatRec.FlagLinkChain) != 0
            && Find(_dirLinks, "dir_" + CatRec.U32(r, CatRec.Special)) is { } dir && CatRec.Type(dir) == CatRec.Folder)
        { link = true; folder = true; src = dir; contentId = CatRec.U32(dir, CatRec.Id); }

        int mode = CatRec.U16(src, CatRec.Mode);
        bool compressed = !folder && (src[CatRec.OwnerFlags] & CatRec.OwnerCompressed) != 0;
        var data = folder ? null : ForkData.Parse(src.AsSpan(CatRec.DataFork));
        long size = data == null ? 0 : (long)data.LogicalSize;
        if (compressed && size == 0) size = Decmpfs.UncompressedSize(AttributeOrNull(contentId, Decmpfs.AttributeName)) ?? 0;
        return new HfsEntry
        {
            Id = id, ParentId = parent, DiskName = name, ContentId = contentId, IsHardLink = link, IsCompressed = compressed,
            Kind = folder ? EntryKind.Folder : (mode & 0xF000) == 0xA000 ? EntryKind.Symlink : EntryKind.File,
            Size = size, ItemCount = folder ? (int)CatRec.U32(src, CatRec.Valence) : 0,
            Created = HfsDate.ToUtc(CatRec.U32(src, CatRec.Created)), Modified = HfsDate.ToUtc(CatRec.U32(src, CatRec.Modified)),
            IsHidden = name.StartsWith('.') || (CatRec.U16(r, CatRec.FinderFlags) & 0x4000) != 0 || (src[CatRec.OwnerFlags] & 0x80) != 0,
            IsLocked = (CatRec.U16(src, CatRec.Flags) & CatRec.FlagLocked) != 0 && !folder || (src[CatRec.OwnerFlags] & CatRec.OwnerImmutable) != 0 || (src[CatRec.AdminFlags] & CatRec.OwnerImmutable) != 0,
            Data = data, Resource = folder ? null : ForkData.Parse(src.AsSpan(CatRec.ResourceFork)),
        };
    }

    /// <summary>Items that belong to the file system itself and are never shown.</summary>
    private static bool IsInternal(uint parent, string name) => parent == CatalogId.Root &&
        name is FileLinkFolder or DirLinkFolder or ".journal" or ".journal_info_block" or TrashName;

    private T Locked<T>(Func<T> f)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try { return f(); } catch (Exception e) when (IsBadData(e)) { throw BNode.Damaged(); }
        }
    }
    /// <summary>Damaged lengths and offsets surface as range errors while parsing; users see one clear message instead.</summary>
    private static bool IsBadData(Exception e) => e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException;

    public List<HfsEntry> List(uint folderId) => Locked(() =>
    {
        var result = new List<HfsEntry>();
        foreach (var rec in _catalog.From(Keys.Catalog(folderId, "")))
        {
            var key = BTree.Key(rec);
            if (Keys.CatalogParent(key) != folderId) break;
            var data = BTree.Data(rec); int type = CatRec.Type(data);
            if (type is not (CatRec.File or CatRec.Folder) || data.Length < (type == CatRec.File ? CatRec.FileSize : CatRec.FolderSize)) continue;
            string name = Keys.CatalogNameString(key);
            if (!IsInternal(folderId, name)) result.Add(ToEntry(folderId, name, data));
        }
        return result;
    });

    public HfsEntry? Get(uint id) => Locked(() => ById(id) is { } x ? ToEntry(x.Parent, x.Name, x.Record) : null);

    public HfsEntry? Lookup(uint folderId, string name) => Locked(() =>
    {
        string disk = HfsText.ToDisk(name);
        if (disk.Length is 0 or > 255) return null;
        var rec = _catalog.Find(Keys.Catalog(folderId, disk), out var key);
        return rec == null ? null : ToEntry(folderId, Keys.CatalogNameString(key), rec);
    });

    /// <summary>Folders from the root down to and including the given folder.</summary>
    public List<HfsEntry> PathTo(uint folderId) => Locked(() =>
    {
        var path = new List<HfsEntry>(); uint id = folderId;
        while (id >= CatalogId.Root && path.Count < 1000)
        {
            if (ById(id) is not { } x) break;
            path.Insert(0, ToEntry(x.Parent, x.Name, x.Record)); id = x.Parent;
        }
        return path;
    });

    /// <summary>Streams every item whose name contains the text. The lock is released between batches.</summary>
    public IEnumerable<HfsEntry> Search(string text, CancellationToken ct)
    {
        uint node = Locked(() => _catalog.FirstLeaf); uint guard = 0;
        string needle = text.Trim();
        while (node != 0)
        {
            ct.ThrowIfCancellationRequested();
            var batch = Locked(() =>
            {
                var found = new List<HfsEntry>();
                for (int i = 0; i < 32 && node != 0; i++)
                {
                    if (++guard > _catalog.TotalNodes) { node = 0; break; }
                    var n = _catalog.ReadUncached(node);
                    if (n.Kind != BNode.Leaf) { node = 0; break; } // the index changed underneath us
                    foreach (var rec in n.Records)
                    {
                        var key = BTree.Key(rec); uint parent = Keys.CatalogParent(key);
                        if (parent < CatalogId.Root || parent == _fileLinks || parent == _dirLinks) continue;
                        int type = ReadUInt16BigEndian(rec.AsSpan(key.Length));
                        if (type is not (CatRec.File or CatRec.Folder)) continue;
                        string name = Keys.CatalogNameString(key);
                        if (IsInternal(parent, name) || !HfsText.ToDisplay(name).Contains(needle, StringComparison.CurrentCultureIgnoreCase)) continue;
                        if (!InTrash(parent)) found.Add(ToEntry(parent, name, BTree.Data(rec)));
                    }
                    node = n.Next;
                }
                return found;
            });
            foreach (var e in batch) yield return e;
        }
    }

    internal byte[]? AttributeOrNull(uint fileId, string name)
    {
        var r = _attributes?.Find(Keys.Attribute(fileId, name));
        if (r == null || r.Length < 16 || ReadUInt32BigEndian(r) != 0x10) return null;
        int size = (int)Math.Min(ReadUInt32BigEndian(r.AsSpan(12)), (uint)(r.Length - 16));
        return r.AsSpan(16, size).ToArray();
    }

    /// <summary>Opens a file's content. For a symlink this is the target path.</summary>
    public Stream OpenRead(HfsEntry e) => Locked<Stream>(() =>
    {
        if (e.Data == null) throw new HfsException("Folders can't be opened as files.");
        if (e.IsCompressed && e.Data.LogicalSize == 0)
        {
            var attr = AttributeOrNull(e.ContentId, Decmpfs.AttributeName) ?? throw new HfsException("This file's compressed data can't be found.");
            return Decmpfs.Open(attr, () => Fork(e.Resource!, e.ContentId, true));
        }
        return Fork(e.Data, e.ContentId, false);
    });

    private ForkStream Fork(ForkData f, uint id, bool resource)
    {
        var ex = ForkExtents(f, id, resource);
        if ((long)f.LogicalSize < 0 || (long)f.LogicalSize > ex.Sum(x => (long)x.Count) * _vh.BlockSize) throw BNode.Damaged();
        return new ForkStream(this, ex, (long)f.LogicalSize);
    }

    internal void ReadBlocks(long offset, Span<byte> into)
    {
        lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); _store.Read(offset, into); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            try { if (IsEditable) CloseEditing(); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            _disposed = true;
            _store.Dispose();
        }
    }
}

/// <summary>Seekable, read-only view of a file's data.</summary>
internal sealed class ForkStream(HfsVolume vol, List<Extent> extents, long length) : Stream
{
    private long _pos;
    public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _pos; set => _pos = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        if (_pos >= length || buffer.Length == 0) return 0;
        int want = (int)Math.Min(Math.Min(buffer.Length, length - _pos), 4 << 20);
        long at = 0;
        foreach (var e in extents)
        {
            long len = e.Count * vol.BlockSize;
            if (_pos < at + len)
            {
                int n = (int)Math.Min(want, at + len - _pos);
                vol.ReadBlocks(e.Start * vol.BlockSize + (_pos - at), buffer[..n]);
                _pos += n;
                return n;
            }
            at += len;
        }
        return 0;
    }
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => length + offset };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
