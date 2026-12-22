namespace Hfs.Core;

/// <summary>An item in the app's trash folder on the drive.</summary>
public sealed record TrashedItem(uint SlotId, uint OriginalParent, DateTime DeletedUtc, HfsEntry Item);

/// <summary>A small file to add together with others in one step.</summary>
public sealed record NewFile(uint Parent, string Name, byte[] Data, DateTime? Created = null, DateTime? Modified = null);

public sealed partial class HfsVolume
{
    private const int GroupSize = 32; // small enough that a group's index changes fit in any drive's journal
    internal const string TrashName = ".HFS Reader Trash";
    private const string TimeMachine = "Backups.backupdb";

    private T Edit<T>(Func<T> f, CancellationToken ct = default)
    {
        _editGate.Wait(ct);
        try { return f(); } finally { _editGate.Release(); }
    }

    // ---- guards ----

    private void RequireWritableFolder(uint folderId)
    {
        uint id = folderId; int hops = 0;
        while (id != CatalogId.Root)
        {
            var x = ById(id) ?? throw new HfsException("The destination folder no longer exists.");
            if (CatRec.Type(x.Record) != CatRec.Folder) throw new HfsException("The destination isn't a folder.");
            if (id == _fileLinks || id == _dirLinks) throw new HfsException("This folder is shared by several backups, so it's read-only here.");
            if (x.Parent == CatalogId.Root && x.Name == TimeMachine) throw new HfsException("Time Machine backups are read-only here.");
            if (++hops > 1000) throw BNode.Damaged();
            id = x.Parent;
        }
        var rec = ById(folderId)!.Value.Record;
        if ((rec[CatRec.OwnerFlags] & CatRec.OwnerImmutable) != 0) throw new HfsException("The destination folder is locked on the Mac.");
    }

    private (uint Parent, string Name, byte[] Record) RequireEditable(uint id)
    {
        if (id < CatalogId.FirstUser) throw new HfsException("This item is part of the drive itself.");
        var x = ById(id) ?? throw new HfsException("The item no longer exists.");
        if (x.Parent == CatalogId.Root && x.Name is FileLinkFolder or DirLinkFolder or ".journal" or ".journal_info_block") throw new HfsException("This item is part of the drive itself.");
        if (x.Parent == CatalogId.Root && x.Name == TimeMachine) throw new HfsException("Time Machine backups are read-only here.");
        var e = ToEntry(x.Parent, x.Name, x.Record);
        if (e.IsHardLink || (CatRec.U16(x.Record, CatRec.Flags) & CatRec.FlagLinkChain) != 0) throw new HfsException($"“{e.Name}” is a hard link shared with other folders, so it's read-only here.");
        if (e.IsLocked) throw new HfsException($"“{e.Name}” is locked on the Mac.");
        RequireWritableFolder(x.Parent);
        return x;
    }

    private static string RequireName(string name)
    {
        if (HfsText.ValidateNewName(name) is { } why) throw new HfsException(why);
        return HfsText.ToDisk(name);
    }

    // ---- record helpers (inside a transaction) ----

    private uint NewId()
    {
        uint id = _vh.NextCatalogId;
        if (id >= uint.MaxValue - 1 || id < CatalogId.FirstUser) throw new HfsException("This drive has used up its file numbers.");
        _vh.NextCatalogId = id + 1; return id;
    }

    private void UpdateParent(uint folderId, int items, int folders)
    {
        var x = ById(folderId) ?? throw new HfsException("The folder no longer exists.");
        var r = x.Record; uint now = HfsDate.Now;
        CatRec.U32(r, CatRec.Valence, checked((uint)(CatRec.U32(r, CatRec.Valence) + items)));
        if ((CatRec.U16(r, CatRec.Flags) & CatRec.FlagHasFolderCount) != 0) CatRec.U32(r, CatRec.SubfolderCount, checked((uint)(CatRec.U32(r, CatRec.SubfolderCount) + folders)));
        CatRec.U32(r, CatRec.Modified, now); CatRec.U32(r, CatRec.AttrModified, now);
        _catalog.Update(Keys.Catalog(x.Parent, x.Name), r);
    }

    private void AddRecord(uint parent, string disk, uint id, byte[] rec)
    {
        bool file = CatRec.Type(rec) == CatRec.File;
        if (Find(parent, disk) != null) throw new HfsException($"An item named “{HfsText.ToDisplay(disk)}” already exists here.");
        _catalog.Insert(Keys.Catalog(id, ""), CatRec.Thread(file, parent, disk));
        _catalog.Insert(Keys.Catalog(parent, disk), rec);
        UpdateParent(parent, 1, file ? 0 : 1);
    }

    private byte[] NewRecord(bool file, uint parent, uint id, DateTime? created, DateTime? modified)
    {
        var p = ById(parent)!.Value.Record; var r = new byte[file ? CatRec.FileSize : CatRec.FolderSize]; uint now = HfsDate.Now;
        CatRec.U16(r, 0, file ? CatRec.File : CatRec.Folder);
        CatRec.U16(r, CatRec.Flags, (ushort)(file ? CatRec.FlagThread : CatRec.U16(p, CatRec.Flags) & CatRec.FlagHasFolderCount));
        CatRec.U32(r, CatRec.Id, id);
        CatRec.U32(r, CatRec.Created, created is { } c ? HfsDate.FromUtc(c) : now); CatRec.U32(r, CatRec.Modified, modified is { } m ? HfsDate.FromUtc(m) : now);
        CatRec.U32(r, CatRec.AttrModified, now); CatRec.U32(r, CatRec.Accessed, now);
        CatRec.U32(r, CatRec.Owner, CatRec.U32(p, CatRec.Owner)); CatRec.U32(r, CatRec.Group, CatRec.U32(p, CatRec.Group));
        CatRec.U16(r, CatRec.Mode, file ? (ushort)0x81A4 : (ushort)0x41ED); // rw-r--r-- / rwxr-xr-x
        return r;
    }

    /// <summary>Copies data into free blocks. Nothing on the drive refers to them until the caller commits.</summary>
    private List<Extent> WriteData(Stream source, long size, IProgress<long>? progress, CancellationToken ct, bool flush = true)
    {
        List<Extent> extents;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsEditable) throw new HfsException("Turn on editing first.");
            long blocks = (size + _vh.BlockSize - 1) / _vh.BlockSize;
            if (blocks + 32 > _vh.FreeBlocks) throw Full();
            extents = _space.Find((uint)blocks, _vh.NextAllocation) ?? throw Full();
            foreach (var e in extents) _space.Set(e, true);
        }
        try
        {
            var buf = new byte[Math.Max(1 << 20, _vh.BlockSize)]; long left = size, done = 0;
            foreach (var e in extents)
            {
                long at = At(e.Start), end = At(e.End);
                while (at < end)
                {
                    ct.ThrowIfCancellationRequested();
                    int room = (int)Math.Min(buf.Length, end - at), n = (int)Math.Min(room, left);
                    if (source.ReadAtLeast(buf.AsSpan(0, n), n, false) < n) throw new HfsException("The source file changed while it was being copied.");
                    int padded = (int)((n + _vh.BlockSize - 1) / _vh.BlockSize * _vh.BlockSize);
                    buf.AsSpan(n, padded - n).Clear();
                    lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); _store.WriteDirect(at, buf.AsSpan(0, padded)); }
                    at += padded; left -= n; done += n; progress?.Report(done);
                }
            }
            if (source.ReadByte() != -1) throw new HfsException("The source file changed while it was being copied.");
            if (flush) lock (_sync) _store.Flush();
            return extents;
        }
        catch { Unreserve(extents); throw; }
    }
    private void Unreserve(List<Extent> extents) { lock (_sync) foreach (var e in extents) _space.Set(e, false); }

    // ---- public operations ----

    public HfsEntry CreateFolder(uint parent, string name, DateTime? created = null, DateTime? modified = null) => Edit(() =>
    {
        string disk = RequireName(name); uint id = 0;
        Transact(() =>
        {
            RequireWritableFolder(parent);
            id = NewId();
            AddRecord(parent, disk, id, NewRecord(false, parent, id, created, modified));
            _vh.FolderCount++;
        });
        return Get(id)!;
    });

    public HfsEntry CreateFile(uint parent, string name, Stream source, long size, DateTime? created = null, DateTime? modified = null, IProgress<long>? progress = null, CancellationToken ct = default) => Edit(() =>
    {
        string disk = RequireName(name); uint id = 0;
        lock (_sync)
        {
            RequireWritableFolder(parent);
            if (Find(parent, disk) != null) throw new HfsException($"An item named “{HfsText.ToDisplay(disk)}” already exists here.");
        }
        var extents = WriteData(source, size, progress, ct);
        CommitData(extents, () =>
        {
            id = NewId();
            var r = NewRecord(true, parent, id, created, modified);
            MakeFork(id, extents, size).Write(r.AsSpan(CatRec.DataFork));
            AddRecord(parent, disk, id, r);
            _vh.FileCount++;
        });
        return Get(id)!;
    }, ct);

    /// <summary>Adds up to 32 small files as one journaled step: either all of them appear or none do. Much faster than one at a time.</summary>
    public void CreateFiles(IReadOnlyList<NewFile> files, CancellationToken ct = default) => Edit(() =>
    {
        if (files.Count == 0) return 0;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(files.Count, GroupSize);
        var names = files.Select(f => RequireName(f.Name)).ToList(); var data = new List<List<Extent>>();
        lock (_sync) foreach (uint p in files.Select(f => f.Parent).Distinct()) RequireWritableFolder(p);
        try
        {
            foreach (var f in files) data.Add(WriteData(new MemoryStream(f.Data), f.Data.Length, null, ct, flush: false));
            lock (_sync) _store.Flush();
        }
        catch { foreach (var e in data) Unreserve(e); throw; }
        CommitData(data.SelectMany(e => e).ToList(), () =>
        {
            for (int i = 0; i < files.Count; i++)
            {
                uint id = NewId(); var r = NewRecord(true, files[i].Parent, id, files[i].Created, files[i].Modified);
                MakeFork(id, data[i], files[i].Data.Length).Write(r.AsSpan(CatRec.DataFork));
                AddRecord(files[i].Parent, names[i], id, r); _vh.FileCount++;
            }
        });
        return 0;
    }, ct);

    // A failed transaction releases what it claimed; if it failed before claiming, release here.
    private void CommitData(List<Extent> extents, Action body)
    {
        bool claimed = false;
        try { Transact(() => { Claim(extents); claimed = true; body(); }); }
        catch { if (!claimed) Unreserve(extents); throw; }
    }

    /// <summary>Replaces a file's content. The old content stays intact until the new one is fully written.</summary>
    public HfsEntry ReplaceFile(uint id, Stream source, long size, DateTime? modified = null, IProgress<long>? progress = null, CancellationToken ct = default) => Edit(() =>
    {
        lock (_sync)
        {
            var x = RequireEditable(id);
            if (ToEntry(x.Parent, x.Name, x.Record).Kind != EntryKind.File) throw new HfsException("Only regular files can be updated.");
        }
        var extents = WriteData(source, size, progress, ct);
        CommitData(extents, () =>
        {
            var (parent, name, r) = RequireEditable(id);
            ReleaseFork(ForkData.Parse(r.AsSpan(CatRec.DataFork)), id, false);
            if ((r[CatRec.OwnerFlags] & CatRec.OwnerCompressed) != 0)
            {
                ReleaseFork(ForkData.Parse(r.AsSpan(CatRec.ResourceFork)), id, true);
                new ForkData().Write(r.AsSpan(CatRec.ResourceFork));
                DeleteAttributes(id, Decmpfs.AttributeName);
                r[CatRec.OwnerFlags] &= unchecked((byte)~CatRec.OwnerCompressed);
                if (_attributes!.From(Keys.Attribute(id, "")).Take(1).All(a => Keys.AttributeFile(BTree.Key(a)) != id)) CatRec.U16(r, CatRec.Flags, (ushort)(CatRec.U16(r, CatRec.Flags) & ~CatRec.FlagHasAttributes));
            }
            MakeFork(id, extents, size).Write(r.AsSpan(CatRec.DataFork));
            CatRec.U32(r, CatRec.Modified, modified is { } m ? HfsDate.FromUtc(m) : HfsDate.Now); CatRec.U32(r, CatRec.AttrModified, HfsDate.Now);
            _catalog.Update(Keys.Catalog(parent, name), r);
        });
        return Get(id)!;
    }, ct);

    public HfsEntry Rename(uint id, string newName) => Edit(() =>
    {
        string disk = RequireName(newName);
        Transact(() => { var x = RequireEditable(id); Relocate(id, x, x.Parent, disk); });
        return Get(id)!;
    });

    public HfsEntry Move(uint id, uint newParent, string? newName = null) => Edit(() =>
    {
        string? disk = newName == null ? null : RequireName(newName);
        Transact(() => { var x = RequireEditable(id); RequireWritableFolder(newParent); Relocate(id, x, newParent, disk ?? x.Name); });
        return Get(id)!;
    });

    private void Relocate(uint id, (uint Parent, string Name, byte[] Record) x, uint newParent, string disk)
    {
        if (x.Parent == newParent && x.Name == disk) return;
        bool file = CatRec.Type(x.Record) == CatRec.File;
        if (!file)
            for (uint p = newParent; p > CatalogId.Root;) { if (p == id) throw new HfsException("A folder can't be moved into itself."); p = (ById(p) ?? throw BNode.Damaged()).Parent; }
        if (Find(newParent, disk) is { } there && CatRec.U32(there, CatRec.Id) != id) throw new HfsException($"An item named “{HfsText.ToDisplay(disk)}” already exists here.");
        _catalog.Delete(Keys.Catalog(x.Parent, x.Name));
        CatRec.U32(x.Record, CatRec.AttrModified, HfsDate.Now);
        _catalog.Insert(Keys.Catalog(newParent, disk), x.Record);
        _catalog.Update(Keys.Catalog(id, ""), CatRec.Thread(file, newParent, disk));
        if (x.Parent == newParent) UpdateParent(newParent, 0, 0);
        else { UpdateParent(x.Parent, -1, file ? 0 : -1); UpdateParent(newParent, 1, file ? 0 : 1); }
    }

    /// <summary>Permanently deletes an item and everything inside it. Refuses up front if any part is protected.</summary>
    public void DeletePermanently(uint id, IProgress<int>? progress = null, CancellationToken ct = default) => Edit(() =>
    {
        var order = new List<uint>();
        lock (_sync)
        {
            RequireEditable(id);
            var stack = new Stack<uint>([id]);
            while (stack.Count > 0)
            {
                uint cur = stack.Pop(); order.Add(cur);
                if (CatRec.Type(ById(cur)!.Value.Record) != CatRec.Folder) continue;
                foreach (var c in List(cur))
                {
                    if (c.IsHardLink) throw new HfsException($"“{c.Name}” inside this folder is a hard link shared with other folders, so the folder can't be deleted here.");
                    if (c.IsLocked) throw new HfsException($"“{c.Name}” inside this folder is locked on the Mac.");
                    stack.Push(c.Id);
                }
            }
        }
        order.Reverse(); // children before their folders
        int done = 0;
        foreach (var group in order.Chunk(GroupSize))
        {
            ct.ThrowIfCancellationRequested();
            try { Transact(() => { foreach (uint item in group) DeleteOne(item); }); }
            catch (HfsException) when (IsEditable && group.Length > 1) { foreach (uint item in group) Transact(() => DeleteOne(item)); } // too much for one step
            progress?.Report(done += group.Length);
        }
        return 0;
    }, ct);

    private void DeleteOne(uint id)
    {
        var (parent, name, r) = ById(id) ?? throw new HfsException("The item no longer exists.");
        bool file = CatRec.Type(r) == CatRec.File;
        if (file)
        {
            ReleaseFork(ForkData.Parse(r.AsSpan(CatRec.DataFork)), id, false);
            ReleaseFork(ForkData.Parse(r.AsSpan(CatRec.ResourceFork)), id, true);
        }
        else if (CatRec.U32(r, CatRec.Valence) != 0) throw new HfsException("The folder isn't empty.");
        DeleteAttributes(id);
        _catalog.Delete(Keys.Catalog(parent, name));
        _catalog.Delete(Keys.Catalog(id, ""));
        UpdateParent(parent, -1, file ? 0 : -1);
        if (file) _vh.FileCount--; else _vh.FolderCount--;
    }

    // ---- trash: each deleted item gets its own slot folder, named after where it came from ----

    private uint TrashId => Find(CatalogId.Root, TrashName) is { } r && CatRec.Type(r) == CatRec.Folder ? CatRec.U32(r, CatRec.Id) : 0;
    private bool InTrash(uint folder)
    {
        uint trash = TrashId; if (trash == 0) return false;
        for (int i = 0; folder > CatalogId.Root && i < 1000; i++) { if (folder == trash) return true; if (ById(folder) is not { } x) return false; folder = x.Parent; }
        return false;
    }

    public void MoveToTrash(uint id) => Edit(() =>
    {
        Transact(() =>
        {
            var x = RequireEditable(id);
            uint trash = TrashId;
            if (trash == 0)
            {
                trash = NewId(); var r = NewRecord(false, CatalogId.Root, trash, null, null);
                CatRec.U16(r, CatRec.FinderFlags, 0x4000); // hidden in Finder
                AddRecord(CatalogId.Root, TrashName, trash, r); _vh.FolderCount++;
            }
            uint slot = NewId();
            AddRecord(trash, $"{x.Parent}-{HfsDate.Now}-{slot}", slot, NewRecord(false, trash, slot, null, null)); _vh.FolderCount++;
            Relocate(id, x, slot, x.Name);
        });
        return 0;
    });

    public List<TrashedItem> ListTrash() => Locked(() =>
    {
        var result = new List<TrashedItem>(); uint trash = TrashId;
        if (trash == 0) return result;
        foreach (var slot in List(trash))
        {
            var p = slot.DiskName.Split('-');
            if (!slot.IsFolder || p.Length != 3 || !uint.TryParse(p[0], out uint parent) || !uint.TryParse(p[1], out uint when)) continue;
            foreach (var item in List(slot.Id)) result.Add(new(slot.Id, parent, HfsDate.ToUtc(when) ?? DateTime.UtcNow, item));
        }
        return result;
    });

    /// <summary>Puts an item back. If its folder is gone it returns to the top of the drive; a taken name gets a number.</summary>
    public HfsEntry Restore(TrashedItem t) => Edit(() =>
    {
        Transact(() =>
        {
            var x = RequireEditable(t.Item.Id);
            uint parent = ById(t.OriginalParent) is { } f && CatRec.Type(f.Record) == CatRec.Folder && !InTrash(t.OriginalParent) ? t.OriginalParent : CatalogId.Root;
            Relocate(t.Item.Id, x, parent, Unused(parent, x.Name));
            if (CatRec.U32(ById(t.SlotId)!.Value.Record, CatRec.Valence) == 0) DeleteOne(t.SlotId);
        });
        return Get(t.Item.Id)!;
    });

    public void DeleteFromTrash(TrashedItem t, CancellationToken ct = default) => DeletePermanently(t.SlotId, null, ct);

    private string Unused(uint parent, string disk)
    {
        if (Find(parent, disk) == null) return disk;
        int dot = disk.LastIndexOf('.'); string ext = dot > 0 && disk.Length - dot <= 12 ? disk[dot..] : "", stem = disk[..(disk.Length - ext.Length)];
        for (int i = 2; ; i++)
        {
            string tail = $" {i}{ext}", s = stem.Length + tail.Length > 255 ? stem[..(255 - tail.Length)] : stem;
            if (Find(parent, s + tail) == null) return s + tail;
        }
    }

    public string UnusedName(uint parent, string name) => Locked(() => HfsText.ToDisplay(Unused(parent, HfsText.ToDisk(name))));
}
