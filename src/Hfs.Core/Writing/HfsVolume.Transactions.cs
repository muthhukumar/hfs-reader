namespace Hfs.Core;

public sealed partial class HfsVolume
{
    private Journal? _journal;
    private Allocator _space = null!;
    private readonly SemaphoreSlim _editGate = new(1, 1);
    private readonly List<Extent> _claimed = [], _toFree = [];
    private bool _specialFilesChanged, _markedInUse;
    public bool IsEditable { get; private set; }

    /// <summary>
    /// Unlocks writing. Checks the whole volume first and refuses if anything is wrong, so existing damage is never made worse.
    /// </summary>
    public void EnableEditing(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        lock (_sync)
        {
            if (IsEditable) return;
            if (EditBlocker != null) throw new HfsException(EditBlocker);
            var report = Check(progress, ct);
            if (!report.IsHealthy) { EditBlocker = "This drive has problems in its file index, so editing stays off. Run First Aid on a Mac."; throw new HfsException(EditBlocker); }

            (_store.Device as IWriteSwitch)?.EnableWrite();
            if (!_store.Device.CanWrite) throw new HfsException("The drive can't be opened for writing.");
            var j = Journal.Open(_store.Device, At(_vh.JournalInfoBlock));
            if (j.BlockUnit % _store.Device.SectorSize != 0 || _vh.BlockSize % _store.Device.SectorSize != 0) throw new HfsException("This drive's layout doesn't match its hardware, so it can only be read.");
            if (!j.IsClean) { _store.ApplyRecovered(); j.ResetAfterReplay(); }
            _journal = j;
            LoadSpace();
            IsEditable = true;
        }
    }

    private void LoadSpace()
    {
        var file = new MetaFile(_store, _vh.BlockSize, ForkExtents(_vh.Allocation, CatalogId.Allocation, false));
        long need = (_vh.TotalBlocks + 7L) / 8;
        var bits = new byte[(need + 15) & ~7L];
        for (long at = 0; at < need;) { int n = (int)Math.Min(1 << 20, need - at); file.Read(at, n).CopyTo(bits, at); at += n; }
        _space = new Allocator(bits, _vh.TotalBlocks);
    }

    /// <summary>Runs a change as one journaled unit. If anything fails the volume is left exactly as before.</summary>
    private void Transact(Action body, bool closing = false)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsEditable) throw new HfsException("Turn on editing first.");
            _claimed.Clear(); _toFree.Clear(); _specialFilesChanged = false;
            int freed = 0;
            try
            {
                body();
                foreach (var e in _toFree) { _space.Set(e, false); freed++; _vh.FreeBlocks += e.Count; }
                var map = new MetaFile(_store, _vh.BlockSize, ForkExtents(_vh.Allocation, CatalogId.Allocation, false));
                foreach (var e in _claimed.Concat(_toFree))
                {
                    int first = (int)(e.Start >> 3), last = (int)((e.End - 1) >> 3);
                    map.Write(first, _space.Bitmap[first..(last + 1)]);
                }
                _vh.ModifyDate = HfsDate.Now; _vh.WriteCount++;
                _vh.LastMountedVersion = VolumeHeader.MountedJournaled;
                _vh.AttributeBits = closing ? _vh.AttributeBits | VolumeHeader.AttrUnmounted : _vh.AttributeBits & ~VolumeHeader.AttrUnmounted;
                var h = _vh.ToBytes();
                _store.WriteMeta(VolumeHeader.Offset, h);
                if (_specialFilesChanged) foreach (long at in AlternateHeaders()) _store.WriteMeta(at, h);
                _store.Commit(_journal!);
                _markedInUse = !closing;
            }
            catch (Exception x)
            {
                if (_store.Faulted)
                {
                    IsEditable = false; EditBlocker = "Writing to the drive failed. Reconnect it; its journal will restore a consistent state.";
                    throw;
                }
                _store.DiscardDirty();
                for (int i = 0; i < freed; i++) _space.Set(_toFree[i], true);
                foreach (var e in _claimed) _space.Set(e, false);
                Load(false);
                if (IsBadData(x)) throw BNode.Damaged();
                throw;
            }
        }
    }

    /// <summary>Backup copies of the volume header: normally 1 KB before the end of the partition.</summary>
    internal List<long> AlternateHeaders()
    {
        var found = new List<long>(); var b = new byte[2];
        foreach (long at in new[] { _store.Device.Length - 1024, TotalBytes - 1024 }.Distinct())
        {
            if (at <= VolumeHeader.Offset || at + 512 > _store.Device.Length) continue;
            _store.Read(at, b);
            if (VolumeHeader.HasSignature(b)) found.Add(at);
        }
        return found;
    }

    /// <summary>Records blocks as used. They must already be marked in the in-memory map.</summary>
    private void Claim(IEnumerable<Extent> extents)
    {
        foreach (var e in extents) { _claimed.Add(e); _vh.FreeBlocks -= e.Count; _vh.NextAllocation = e.End < _vh.TotalBlocks ? e.End : 0; }
    }

    private static HfsException Full() => new("There isn't enough free space on the drive.");

    private void GrowTree(BTree tree, ForkData fork, uint id)
    {
        uint unit = (uint)Math.Max(1, tree.NodeSize / _vh.BlockSize);
        long bytes = Math.Clamp((long)fork.ClumpSize, 8L * tree.NodeSize, 8L << 20);
        uint want = (uint)Math.Max(unit, (bytes / _vh.BlockSize) / unit * unit);
        Extent? run;
        while ((run = _space.FindContiguous(want, _vh.NextAllocation)) == null)
        {
            if (want == unit) throw Full();
            want = Math.Max(unit, want / 2 / unit * unit);
        }
        var ext = run.Value;
        _space.Set(ext, true); Claim([ext]);
        // These blocks are free on disk, so zeroing them ahead of the commit can't harm anything.
        var zero = new byte[Math.Min(1 << 20, ext.Count * _vh.BlockSize)];
        for (long o = 0, len = (long)ext.Count * _vh.BlockSize; o < len; o += zero.Length) _store.WriteDirect(At(ext.Start) + o, zero.AsSpan(0, (int)Math.Min(zero.Length, len - o)));
        _store.Flush();

        int inline = fork.Extents.TakeWhile(e => e.Count > 0).Count(); long inlineBlocks = fork.Extents.Sum(e => (long)e.Count);
        if (inline > 0 && inlineBlocks == fork.TotalBlocks && fork.Extents[inline - 1].End == ext.Start) fork.Extents[inline - 1] = new(fork.Extents[inline - 1].Start, fork.Extents[inline - 1].Count + ext.Count);
        else if (inline < 8) fork.Extents[inline] = ext;
        else if (id == CatalogId.Extents) throw new HfsException("The drive is too fragmented to record more files.");
        else AppendOverflow(id, false, (uint)inlineBlocks, fork.TotalBlocks, ext);
        fork.TotalBlocks += ext.Count; fork.LogicalSize = (ulong)fork.TotalBlocks * _vh.BlockSize;
        tree.File.Extents.Add(ext);
        _specialFilesChanged = true;
    }

    private void AppendOverflow(uint id, bool resource, uint firstKey, uint total, Extent ext)
    {
        uint at = firstKey;
        while (at < total)
        {
            var key = Keys.Extents(id, resource, at); var rec = _extents.Find(key) ?? throw BNode.Damaged();
            var ex = new Extent[8]; ForkData.ReadExtents(rec, ex);
            int n = ex.TakeWhile(e => e.Count > 0).Count(); uint blocks = (uint)ex.Sum(e => (long)e.Count);
            if (at + blocks == total && n < 8) { ex[n] = ext; ForkData.WriteExtents(rec, ex); _extents.Update(key, rec); return; }
            if (blocks == 0) throw BNode.Damaged();
            at += blocks;
        }
        var fresh = new byte[64]; ForkData.WriteExtents(fresh, [ext]);
        _extents.Insert(Keys.Extents(id, resource, total), fresh);
    }

    private ForkData MakeFork(uint fileId, List<Extent> extents, long size)
    {
        var f = new ForkData { LogicalSize = (ulong)size, TotalBlocks = (uint)extents.Sum(e => (long)e.Count) };
        for (int i = 0; i < Math.Min(8, extents.Count); i++) f.Extents[i] = extents[i];
        uint at = (uint)extents.Take(8).Sum(e => (long)e.Count);
        foreach (var group in extents.Skip(8).Chunk(8))
        {
            var rec = new byte[64]; ForkData.WriteExtents(rec, group);
            _extents.Insert(Keys.Extents(fileId, false, at), rec);
            at += (uint)group.Sum(e => (long)e.Count);
        }
        return f;
    }

    private void ReleaseFork(ForkData f, uint fileId, bool resource)
    {
        _toFree.AddRange(ForkExtents(f, fileId, resource));
        uint at = (uint)f.Extents.Sum(e => (long)e.Count);
        while (at < f.TotalBlocks)
        {
            var key = Keys.Extents(fileId, resource, at); var rec = _extents.Find(key) ?? throw BNode.Damaged();
            var ex = new Extent[8]; ForkData.ReadExtents(rec, ex);
            _extents.Delete(key); at += (uint)ex.Sum(e => (long)e.Count);
        }
    }

    private void DeleteAttributes(uint fileId, string? only = null)
    {
        if (_attributes == null) return;
        var keys = new List<byte[]>(); var ex = new Extent[8];
        foreach (var rec in _attributes.From(Keys.Attribute(fileId, only ?? "")))
        {
            var key = BTree.Key(rec).ToArray();
            if (Keys.AttributeFile(key) != fileId || (only != null && Keys.Utf16(Keys.AttributeName(key)) != only)) break;
            keys.Add(key);
            var data = BTree.Data(rec); uint type = CatRec.U32(data, 0);
            Array.Clear(ex);
            if (type == 0x20) ForkData.ReadExtents(data.AsSpan(8 + 16), ex);
            else if (type == 0x30) ForkData.ReadExtents(data.AsSpan(8), ex);
            foreach (var e in ex) if (e.Count > 0) _toFree.Add(e);
        }
        foreach (var k in keys) _attributes.Delete(k);
    }

    /// <summary>Finishes pending work and marks the volume as cleanly ejected. Editing is off afterwards.</summary>
    public void CloseEditing()
    {
        _editGate.Wait();
        try
        {
            lock (_sync)
            {
                if (!IsEditable) return;
                if (_markedInUse) Transact(() => { }, closing: true);
                _store.Flush(); IsEditable = false;
            }
        }
        finally { _editGate.Release(); }
    }
}
