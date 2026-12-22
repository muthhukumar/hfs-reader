using ImageGen;
namespace Hfs.Core.Tests;

public class StressTests
{
    private sealed class Model { public Dictionary<uint, (uint Parent, string Name, byte[]? Data)> Items = []; }

    private static void Compare(HfsVolume v, Model m)
    {
        v.Healthy(); int seen = 0;
        void Walk(uint f) { foreach (var e in v.List(f)) { var x = m.Items[e.Id]; Assert.Equal(x.Parent, f); Assert.Equal(x.Name, e.Name); seen++; if (e.IsFolder) { Assert.Null(x.Data); Walk(e.Id); } else Assert.True(x.Data!.AsSpan().SequenceEqual(v.ReadAll(e))); } }
        Walk(2); Assert.Equal(m.Items.Count, seen);
    }

    [Theory] [InlineData(1, 4096u, 4096)] [InlineData(2, 4096u, 8192)] [InlineData(3, 512u, 4096)] [InlineData(4, 8192u, 8192)] [InlineData(5, 1024u, 4096)] [InlineData(6, 4096u, 4096)]
    public void RandomOperationsMatchAReferenceModel(int seed, uint bs, int node)
    {
        var r = new Random(seed); var d = Kit.Blank(24, new(BlockSize: bs, CatalogNodeSize: node, ClumpBytes: 8192, CatalogBytes: 32768, ExtentsBytes: 16384, JournalBytes: 512 * 1024, CaseSensitive: seed % 2 == 0));
        var v = Kit.Editable(d); var m = new Model(); int refused = 0;
        string[] parts = ["a", "b", "c", "X", "Y", "Z", " ", "é", "ü", "ß", "日", "本", "🎉", "_", "-", "1"];
        string Name() { var s = string.Concat(Enumerable.Range(0, r.Next(1, r.Next(5) == 0 ? 120 : 12)).Select(_ => parts[r.Next(parts.Length)])).Trim(); return s.Length > 0 ? s : "n" + r.Next(100000); }
        uint Folder() { var f = m.Items.Where(i => i.Value.Data == null).Select(i => i.Key).ToList(); return f.Count == 0 || r.Next(4) == 0 ? 2 : f[r.Next(f.Count)]; }
        uint Any() => m.Items.Keys.ElementAt(r.Next(m.Items.Count));
        for (int i = 0; i < 2500; i++)
        {
            int op = r.Next(100);
            try
            {
                if (op < 45 || m.Items.Count < 5) { uint p = Folder(); var name = Name(); var data = Kit.Bytes(r.Next(6) == 0 ? r.Next(400_000) : r.Next(9000), i); var e = v.Put(p, name, data); m.Items[e.Id] = (p, name, data); }
                else if (op < 49) { var l = Enumerable.Range(0, r.Next(1, 33)).Select(k => new NewFile(Folder(), Name(), Kit.Bytes(r.Next(9000), i * 40 + k))).ToList(); v.CreateFiles(l); foreach (var f in l) m.Items[v.Lookup(f.Parent, f.Name)!.Id] = (f.Parent, f.Name, f.Data); }
                else if (op < 55) { uint p = Folder(); var name = Name(); m.Items[v.CreateFolder(p, name).Id] = (p, name, null); }
                else if (op < 65) { uint id = Any(); var name = Name(); v.Rename(id, name); m.Items[id] = m.Items[id] with { Name = name }; }
                else if (op < 75) { uint id = Any(), p = Folder(); v.Move(id, p); m.Items[id] = m.Items[id] with { Parent = p }; }
                else if (op < 85) { uint id = Any(); if (m.Items[id].Data == null) continue; var data = Kit.Bytes(r.Next(60_000), -i); v.ReplaceFile(id, new MemoryStream(data), data.Length); m.Items[id] = m.Items[id] with { Data = data }; }
                else
                {
                    uint id = Any(); v.DeletePermanently(id);
                    var gone = new Queue<uint>([id]); while (gone.TryDequeue(out uint g)) { m.Items.Remove(g); foreach (var c in m.Items.Where(x => x.Value.Parent == g).Select(x => x.Key).ToList()) gone.Enqueue(c); }
                }
            }
            catch (HfsException) { refused++; }
            if (i % 50 == 0) v.Healthy();
            if (i % 500 == 499) { v.Dispose(); v = HfsVolume.Open(d); Compare(v, m); v.EnableEditing(); }
        }
        Compare(v, m); Assert.InRange(refused, 1, 1200); v.Dispose();
    }

    /// <summary>Cuts power at every write, with un-flushed writes landing in any combination, and requires a clean before-or-after state.</summary>
    [Theory] [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public void PulledCableLeavesOldOrNewState(int op)
    {
        var d = Kit.Blank(4, new(CatalogNodeSize: 4096, ClumpBytes: 8192, CatalogBytes: 8192, ExtentsBytes: 8192, AttributesBytes: 16384, JournalBytes: 512 * 1024));
        uint dir, file; var oldData = Kit.Bytes(30_000, 1); var newData = Kit.Bytes(45_000, 2);
        using (var v = Kit.Editable(d)) { dir = v.CreateFolder(2, "dir").Id; file = v.Put(dir, "file", oldData).Id; for (int i = 0; i < (op == 6 ? 9 : 5); i++) v.Put(dir, $"filler with a longish name {i}", [1]); }
        var start = (byte[])d.Data.Clone(); var rec = new RecordingDevice(d);
        string State(HfsVolume v) { var s = new System.Text.StringBuilder(); void W(uint f, string p) { foreach (var e in v.List(f)) { s.Append(p + e.Name + (e.IsFolder ? "/" : "=" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(v.ReadAll(e)))) + "\n"); if (e.IsFolder) W(e.Id, p + e.Name + "/"); } } W(2, ""); return s + "trash:" + v.ListTrash().Count; }
        string before, after;
        using (var v = HfsVolume.Open(new MemoryDevice((byte[])start.Clone()))) before = State(v);
        var w = Kit.Editable(rec);
        switch (op)
        {
            case 0: w.Put(2, "added", newData); break;
            case 1: w.ReplaceFile(file, new MemoryStream(newData), newData.Length); break;
            case 2: w.Rename(file, "renamed to something much longer than before"); break;
            case 3: w.Move(file, 2); break;
            case 4: w.DeletePermanently(file); break;
            case 5: w.MoveToTrash(file); break;
            case 7: w.CreateFiles(Enumerable.Range(0, 12).Select(i => new NewFile(i % 2 == 0 ? dir : 2, $"grouped file number {i}", Kit.Bytes(i * 900, i))).ToList()); break;
            case 6: w.CreateFolder(2, "forces the index to split and grow " + new string('z', 150)); break;
        }
        after = State(w); Assert.NotEqual(before, after);
        var r = new Random(op); int old = 0, fresh = 0;
        for (int cut = 0; cut <= rec.Log.Count; cut++)
            for (int variant = 0; variant < 4; variant++)
            {
                var disk = (byte[])start.Clone(); int lastFlush = rec.Log.FindLastIndex(Math.Max(0, cut - 1), x => x == null); if (cut == 0) lastFlush = -1;
                for (int i = 0; i < cut; i++)
                {
                    if (rec.Log[i] is not { } x) continue;
                    bool pending = i > lastFlush;
                    if (pending && variant == 1 && r.Next(2) == 0) continue;                 // lost from the drive's cache
                    int n = pending && variant >= 2 ? r.Next(x.Data.Length / 512 + 1) * 512 : x.Data.Length; // torn write
                    x.Data.AsSpan(0, n).CopyTo(disk.AsSpan((int)x.Off));
                }
                using var v = HfsVolume.Open(new MemoryDevice(disk)); v.Healthy(); string s = State(v);
                Assert.True(s == before || s == after, $"cut {cut} variant {variant}: mixed state"); if (s == before) old++; else fresh++;
                v.EnableEditing(); v.Put(2, "after recovery", [1, 2, 3]); v.Healthy();
                v.Dispose(); using var again = HfsVolume.Open(new MemoryDevice(disk)); again.Healthy(); Assert.False(again.RecoveredJournal);
            }
        Assert.True(old > 0 && fresh > 0);
    }

    [Fact] public void WriteFailureStopsEditingAndIsRecoverable()
    {
        var d0 = Kit.Blank(4, new(JournalBytes: 512 * 1024)); using (var v = Kit.Editable(d0)) v.Put(2, "keep", Kit.Bytes(20_000, 1));
        for (int n = 0; n < 40; n++)
        {
            var disk = (byte[])d0.Data.Clone(); var v = HfsVolume.Open(new FailingDevice(new MemoryDevice(disk), n)); v.EnableEditing(); bool ok = true;
            try { v.Put(2, "new", Kit.Bytes(9000, 2)); v.Rename(v.Lookup(2, "new")!.Id, "newer"); } catch (IOException) { ok = false; }
            v.Dispose();
            using var a = HfsVolume.Open(new MemoryDevice(disk)); a.Healthy(); Assert.Equal(Kit.Bytes(20_000, 1), a.ReadAll(a.Lookup(2, "keep")!)); if (ok) Assert.NotNull(a.Lookup(2, "newer"));
        }
    }

    [Fact] public void JournalWrapsAroundManyTimes()
    {
        var d = Kit.Blank(8, new(JournalBytes: 512 * 1024)); using var v = Kit.Editable(d); uint id = v.Put(2, "f", [1]).Id;
        for (int i = 0; i < 400; i++) v.Rename(id, "name " + i);
        v.Healthy(); Assert.NotNull(v.Lookup(2, "name 399"));
    }

    [Fact] public void GroupIsAllOrNothing()
    {
        using var v = Kit.Editable(Kit.Blank()); v.Put(2, "taken", [1]); long free = v.FreeBytes;
        Assert.Throws<HfsException>(() => v.CreateFiles([new(2, "a", Kit.Bytes(9000, 1)), new(2, "taken", [2])])); Assert.Null(v.Lookup(2, "a")); Assert.Equal(free, v.FreeBytes); v.Healthy();
        Assert.Throws<HfsException>(() => v.CreateFiles([new(2, "b", Kit.Bytes(9000, 1)), new(2, "c", new byte[30 << 20])])); Assert.Null(v.Lookup(2, "b")); v.Healthy();
    }

    [Fact] public void DeletesFoldersWithManyFiles()
    {
        using var v = Kit.Editable(Kit.Blank()); long free = v.FreeBytes; uint d = v.CreateFolder(2, "d").Id;
        for (int g = 0; g < 40; g++) v.CreateFiles(Enumerable.Range(0, 32).Select(i => new NewFile(d, $"{g}-{i}", [1, 2])).ToList());
        Assert.Equal(1280, v.List(d).Count); v.Healthy(); v.DeletePermanently(d); Assert.Empty(v.List(2)); v.Healthy();
    }

    /// <summary>Game archives are often bigger than 4 GB, where 32-bit sizes would break. Uses a sparse device, so it needs little memory.</summary>
    [Fact] public void FilesLargerThan4GB()
    {
        const long size = (5L << 30) + 12345; using var v = Kit.Editable(SparseDevice.Formatted(6L << 30));
        var e = v.CreateFile(2, "pak", new Pattern(size), size); Assert.Equal(size, e.Size); Assert.Equal(size, v.Lookup(2, "pak")!.Size); v.Healthy();
        using var s = v.OpenRead(e); var got = new byte[64]; var want = new byte[64];
        foreach (long at in new[] { 0, (1L << 32) - 30, (1L << 32) + 7_000_000, size - 64 }) { s.Position = at; s.ReadExactly(got); new Pattern(size) { Position = at }.ReadExactly(want); Assert.Equal(want, got); }
    }
}
