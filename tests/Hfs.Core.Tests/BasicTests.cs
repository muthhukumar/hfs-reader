using System.Text;
using ImageGen;
namespace Hfs.Core.Tests;

public class BasicTests
{
    [Theory]
    [InlineData(4096u, 8192, false, false)] [InlineData(4096u, 4096, true, false)] [InlineData(512u, 4096, false, false)]
    [InlineData(8192u, 8192, false, true)] [InlineData(16384u, 8192, true, true)] [InlineData(1024u, 8192, false, false)]
    public void EmptyVolumeThenEverydayWork(uint bs, int node, bool cs, bool be)
    {
        var d = Kit.Blank(16, new("Äpfel", bs, node, CaseSensitive: cs, BigEndianJournal: be));
        using (var v = Kit.Editable(d))
        {
            Assert.Equal("Äpfel", v.Name); Assert.Empty(v.List(2)); v.Healthy();
            var f = v.CreateFolder(2, "Photos"); var data = Kit.Bytes(300_001, 1);
            var a = v.Put(f.Id, "beach.jpg", data); v.Healthy();
            Assert.Equal(data, v.ReadAll(a));
            a = v.Rename(a.Id, "Beach (1).jpg"); a = v.Move(a.Id, 2); v.Healthy();
            Assert.Equal(["Beach (1).jpg", "Photos"], v.List(2).Select(e => e.Name));
            var n = Kit.Bytes(10, 2); a = v.ReplaceFile(a.Id, new MemoryStream(n), n.Length); Assert.Equal(n, v.ReadAll(a)); v.Healthy();
            a = v.ReplaceFile(a.Id, new MemoryStream(), 0); Assert.Empty(v.ReadAll(a)); v.Healthy();
            v.DeletePermanently(f.Id); v.DeletePermanently(a.Id); v.Healthy(); Assert.Empty(v.List(2));
        }
        using var again = HfsVolume.Open(d); Assert.True(again.CleanlyEjected); again.Healthy();
    }

    [Fact] public void OpeningNeverWrites()
    {
        var d = Kit.Blank(); var before = (byte[])d.Data.Clone();
        using (var v = HfsVolume.Open(d)) { v.List(2); v.Check(); Assert.False(v.IsEditable); Assert.Throws<HfsException>(() => v.CreateFolder(2, "x")); Assert.Throws<HfsException>(() => v.Put(2, "x", [1])); }
        Assert.True(before.AsSpan().SequenceEqual(d.Data));
        using (var v = Kit.Editable(d)) { } // enabling and disabling without a change is also silent
        Assert.True(before.AsSpan().SequenceEqual(d.Data));
    }

    [Fact] public void Names()
    {
        var d = Kit.Blank(); using var v = Kit.Editable(d);
        string[] names = ["café.txt", "日本語", "한국어.doc", "🎉 party.png", "a/b", "con", "what?.txt", "Ω≈ç√", "trailing. ", new string('x', 255), "ﬁle", "Å", "ệ"];
        foreach (var n in names) v.Put(2, n, Encoding.UTF8.GetBytes(n));
        v.Healthy();
        foreach (var n in names) Assert.Equal(Encoding.UTF8.GetBytes(n), v.ReadAll(v.Lookup(2, n)!));
        Assert.NotNull(v.Lookup(2, "CAFÉ.TXT")); Assert.NotNull(v.Lookup(2, "cafe\u0301.txt"));
        Assert.Throws<HfsException>(() => v.Put(2, "CAFÉ.txt", [])); Assert.Throws<HfsException>(() => v.Put(2, "a:b", [])); Assert.Throws<HfsException>(() => v.Put(2, new string('é', 200), [])); Assert.Throws<HfsException>(() => v.Put(2, " ", []));
        var c = v.Rename(v.Lookup(2, "café.txt")!.Id, "CAFÉ.txt"); Assert.Equal("CAFÉ.txt", c.Name); v.Healthy();
    }

    [Theory] [InlineData("con", "_con")] [InlineData("a/b:c?.txt", "a_b_c_.txt")] [InlineData("dots...", "dots")] [InlineData("com1.txt", "_com1.txt")] [InlineData("...", "_")] [InlineData("ok.jpg", "ok.jpg")]
    public void WindowsNames(string mac, string win) => Assert.Equal(win, HfsText.ToWindowsName(mac));

    [Fact] public void CaseSensitiveVolumeKeepsBoth()
    {
        using var v = Kit.Editable(Kit.Blank(16, new(CaseSensitive: true)));
        v.Put(2, "a", [1]); v.Put(2, "A", [2]); v.CreateFolder(2, "Sub"); v.CreateFolder(2, "sub"); v.Healthy(); Assert.Equal(4, v.List(2).Count);
    }

    [Fact] public void TrashAndRestore()
    {
        using var v = Kit.Editable(Kit.Blank());
        var f = v.CreateFolder(2, "Trip"); var p = v.Put(f.Id, "p.jpg", [1, 2, 3]);
        v.MoveToTrash(p.Id); v.Healthy(); Assert.Empty(v.List(f.Id)); Assert.Single(v.List(2)); Assert.Empty(v.Search("p.jpg", default));
        v.Put(f.Id, "p.jpg", [9]);
        var back = v.Restore(v.ListTrash().Single()); Assert.Equal("p 2.jpg", back.Name); Assert.Equal(f.Id, back.ParentId); Assert.Empty(v.ListTrash()); v.Healthy();
        v.MoveToTrash(back.Id); v.MoveToTrash(f.Id); Assert.Equal(2, v.ListTrash().Count);
        back = v.Restore(v.ListTrash().Single(t => !t.Item.IsFolder)); Assert.Equal(2u, back.ParentId); // its folder is itself in the trash
        v.DeleteFromTrash(v.ListTrash().Single()); Assert.Empty(v.ListTrash()); v.Healthy();
    }

    [Fact] public void RefusesBadMoves()
    {
        using var v = Kit.Editable(Kit.Blank());
        var a = v.CreateFolder(2, "a"); var b = v.CreateFolder(a.Id, "b");
        Assert.Throws<HfsException>(() => v.Move(a.Id, b.Id)); Assert.Throws<HfsException>(() => v.Move(a.Id, a.Id)); Assert.Throws<HfsException>(() => v.DeletePermanently(16)); Assert.Throws<HfsException>(() => v.MoveToTrash(2));
        var tm = v.CreateFolder(2, "Backups.backupdb"); Assert.Throws<HfsException>(() => v.CreateFolder(tm.Id, "x")); Assert.Throws<HfsException>(() => v.MoveToTrash(tm.Id)); v.Healthy();
    }

    [Fact] public void FullDiskLeavesVolumeIntact()
    {
        using var v = Kit.Editable(Kit.Blank(8));
        Assert.Throws<HfsException>(() => v.Put(2, "big", new byte[9 << 20])); v.Healthy();
        int n = 0; try { for (; ; n++) v.Put(2, "f" + n, Kit.Bytes(200_000, n)); } catch (HfsException e) { Assert.Contains("free space", e.Message); }
        Assert.True(n > 10); v.Healthy(); Assert.Equal(n, v.List(2).Count);
        for (int i = 0; i < n; i += 2) v.DeletePermanently(v.Lookup(2, "f" + i)!.Id);
        var frag = Kit.Bytes(3 << 20, 5); var e2 = v.Put(2, "fragmented", frag); Assert.Equal(frag, v.ReadAll(e2)); v.Healthy();
        Assert.True(v.Check().Facts["fragmented files"] >= 0);
    }

    [Fact] public void HeavilyFragmentedFileUsesOverflowRecords()
    {
        using var v = Kit.Editable(Kit.Blank(8));
        var ids = new List<uint>(); try { while (true) ids.Add(v.Put(2, "s" + ids.Count, Kit.Bytes(4096, 1)).Id); } catch (HfsException) { }
        for (int i = 0; i < ids.Count; i += 2) v.DeletePermanently(ids[i]);
        var big = Kit.Bytes(1_500_000, 3); var e = v.Put(2, "big", big);
        long frag = v.Check().Facts["fragmented files"]; Assert.True(frag >= 1); Assert.Equal(big, v.ReadAll(e)); v.Healthy();
        big = Kit.Bytes(900_000, 4); e = v.ReplaceFile(e.Id, new MemoryStream(big), big.Length); Assert.Equal(big, v.ReadAll(e)); v.Healthy();
        v.DeletePermanently(e.Id); v.Healthy(); Assert.Equal(frag - 1, v.Check().Facts["fragmented files"]);
    }

    [Fact] public void CancelAndShortSourceLeaveNothingBehind()
    {
        using var v = Kit.Editable(Kit.Blank()); long free = v.FreeBytes;
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => v.CreateFile(2, "x", new MemoryStream(new byte[5 << 20]), 5 << 20, progress: new Now(_ => cts.Cancel()), ct: cts.Token));
        Assert.Throws<HfsException>(() => v.CreateFile(2, "x", new MemoryStream(new byte[10]), 20)); Assert.Throws<HfsException>(() => v.CreateFile(2, "x", new MemoryStream(new byte[30]), 20));
        Assert.Equal(free, v.FreeBytes); Assert.Empty(v.List(2)); v.Healthy();
    }
    private sealed class Now(Action<long> a) : IProgress<long> { public void Report(long v) => a(v); }

    [Fact] public void ThousandsOfFilesGrowTheIndex()
    {
        var d = Kit.Blank(64, new(ClumpBytes: 8192, CatalogNodeSize: 4096, CatalogBytes: 32768)); using var v = Kit.Editable(d);
        var f = v.CreateFolder(2, "many");
        for (int i = 0; i < 10_000; i++) v.Put(f.Id, $"Holiday picture number {i * 7919 % 10_000:D5}.jpeg", []);
        v.Healthy(); Assert.Equal(10_000, v.List(f.Id).Count); Assert.Equal(10_000, v.Get(f.Id)!.ItemCount);
        Assert.Equal(["Holiday picture number 00999.jpeg", "Holiday picture number 09990.jpeg", "Holiday picture number 09991.jpeg"], v.Search("NUMBER 0999", default).Concat(v.Search("00999", default)).Select(e => e.Name).Order().Where((_, i) => i is 0 or 1 or 2));
        v.DeletePermanently(f.Id); v.Healthy(); Assert.Empty(v.List(2));
    }

    [Fact] public void DamageBlocksEditing()
    {
        var d = Kit.Blank(); using (var v = Kit.Editable(d)) v.Put(2, "a", Kit.Bytes(50_000, 1));
        uint bitmap = CatRec.U32(d.Data.AsSpan(1024), 128); d.Data[bitmap * 4096 + 200] ^= 0x10; // mark a free block as used
        using var w = HfsVolume.Open(d); Assert.Single(w.List(2)); Assert.Throws<HfsException>(() => w.EnableEditing()); Assert.False(w.IsEditable);
    }

    [Fact] public void RefusesUnjournaledAndForeignVolumes()
    {
        using var v = HfsVolume.Open(Kit.Blank(8, new(Journaled: false))); v.Healthy(); Assert.Throws<HfsException>(() => v.EnableEditing());
        var apfs = new byte[1 << 20]; "NXSB"u8.CopyTo(apfs.AsSpan(32)); Assert.Contains("APFS", Assert.Throws<HfsException>(() => HfsVolume.Open(new MemoryDevice(apfs))).Message);
        Assert.Throws<HfsException>(() => HfsVolume.Open(new MemoryDevice(new byte[1 << 20])));
    }

    [Fact] public void RandomCorruptionNeverCrashesTheReader()
    {
        var d = Kit.Blank(8); using (var v = Kit.Editable(d)) for (int i = 0; i < 60; i++) v.Put(v.CreateFolder(2, "d" + i).Id, "f", Kit.Bytes(5000, i));
        var clean = (byte[])d.Data.Clone(); var r = new Random(7);
        for (int run = 0; run < 400; run++)
        {
            clean.CopyTo(d.Data, 0);
            for (int k = 0; k < 20; k++) d.Data[r.Next(1024, 2_200_000)] = (byte)r.Next(256);
            try { using var v = HfsVolume.Open(d); foreach (var e in v.List(2)) if (e.IsFolder) foreach (var c in v.List(e.Id)) if (!c.IsFolder) v.ReadAll(c); v.Check(); }
            catch (HfsException) { }
        }
    }
}
