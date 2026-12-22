// Checks a real HFS+ drive without changing it and without revealing anything about its content.
//  - The disk handle is opened without write permission, so Windows itself rejects any write.
//  - Output contains only counts, sizes, timings and pass/fail. Never names. File contents are never read.
//  - Write tests run on an overlay: changed blocks go to a temp file that is deleted on exit.
using System.Diagnostics;
using System.Text.RegularExpressions;
using Hfs.Core;
using HfsReader.Helper;

if (args is ["--list"]) { foreach (var p in DiskScanner.Find()) Console.WriteLine($"disk {p.Disk} partition {p.Number} {p.Format} {p.Length / 1_000_000_000} GB removable={p.IsRemovable}"); return 0; }
if (args.Length == 3 && args[0] == HelperServer.Switch) return HelperServer.Run(args[1], int.Parse(args[2]));
if (args is ["--helper-test", var vhdDisk, var helperOut]) return HelperTest.Run(int.Parse(vhdDisk), helperOut);
string outPath = args.Length > 0 ? args[0] : "drivecheck.txt";
var log = new StreamWriter(outPath) { AutoFlush = true };
var clock = Stopwatch.StartNew();
void Say(string s) { s = Regex.Replace(s, "“[^”]*”", "“…”"); log.WriteLine($"[{clock.Elapsed.TotalSeconds,6:F1}s] {s}"); Console.WriteLine(s); }
int failures = 0;
void Expect(bool ok, string what) { if (!ok) failures++; Say((ok ? "PASS  " : "FAIL  ") + what); }
void Report(CheckReport r, string title) { Expect(r.IsHealthy, title); foreach (var (k, v) in r.Problems) Say($"    problem: {k} x{v}"); }
try
{
    var parts = DiskScanner.Find().Where(p => p.Format == MacFormat.Hfs && p.IsRemovable).ToList();
    Say($"HFS+ partitions found: {parts.Count}");
    foreach (var part in parts)
    {
        using var raw = new RawPartition(part);
        Say($"partition {part.Length / 1_000_000_000} GB, sector {raw.SectorSize}, write permission: {raw.CanWrite}");
        using var overlay = new OverlayDevice(raw, false);

        var v = HfsVolume.Open(new SubDevice(overlay, 0, overlay.Length, true, false));
        Say($"opened: journaled={v.IsJournaled} cleanlyEjected={v.CleanlyEjected} journalRecovered={v.RecoveredJournal} caseSensitive={v.IsCaseSensitive} used={v.UsedBytes / 1_000_000_000} GB free={v.FreeBytes / 1_000_000_000} GB");
        Say("edit blocker: " + (v.EditBlocker ?? "none"));
        var r = v.Check();
        foreach (var (k, n) in r.Facts) Say($"    {k}: {n}");
        Report(r, "structure check of the drive as macOS left it");
        Expect(overlay.OverlayBytes == 0, "reading and checking attempted no writes");
        if (!r.IsHealthy || v.EditBlocker != null) { v.Dispose(); continue; }

        // Write tests: all changes land in the overlay, and only touch items created here.
        v.EnableEditing();
        uint files = v.FileCount, folders = v.FolderCount; long free = v.FreeBytes;
        string stamp = "hfsr-test-" + Guid.NewGuid().ToString("N");
        static byte[] Data(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
        byte[] Read(HfsEntry e) { using var s = v.OpenRead(e); var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }
        var root = v.CreateFolder(2, stamp); var sub = v.CreateFolder(root.Id, "sub é 日本");
        var big = Data(60_000_000, 1); var a = v.CreateFile(root.Id, "a.bin", new MemoryStream(big), big.Length);
        Expect(Read(a).AsSpan().SequenceEqual(big), "a 60 MB file reads back identically");
        for (int i = 0; i < 1500; i++) v.CreateFile(sub.Id, $"file with a fairly long name {i * 7919 % 1500:D5}.dat", new MemoryStream(Data(i, i)), i);
        Report(v.Check(), "structure check after adding 1,501 files");
        a = v.Move(v.Rename(a.Id, "renamed.bin").Id, sub.Id);
        var small = Data(12_345, 2); a = v.ReplaceFile(a.Id, new MemoryStream(small), small.Length); Expect(Read(a).AsSpan().SequenceEqual(small), "save-back content reads back identically");
        v.MoveToTrash(a.Id); a = v.Restore(v.ListTrash().Single(t => t.Item.Id == a.Id)); Expect(a.ParentId == sub.Id, "trash and restore");
        Report(v.Check(), "structure check after rename, move, save-back, trash and restore");
        v.Dispose();
        v = HfsVolume.Open(new SubDevice(overlay, 0, overlay.Length, true, false)); Expect(v.CleanlyEjected, "reopens as cleanly ejected"); v.EnableEditing();
        v.DeletePermanently(v.Lookup(2, stamp)!.Id);
        Report(v.Check(), "structure check after deleting the test items");
        Expect(v.FileCount == files, "file count is back to the original");
        Say($"    folders +{v.FolderCount - folders} (the app's trash folder), free space change {(free - v.FreeBytes) / 1024} KB (index growth)");
        Say($"    changed blocks held in the overlay: {overlay.OverlayBytes / 1024} KB");
        v.Dispose();
        Expect(!raw.CanWrite, "the drive was never opened for writing");
    }
}
catch (Exception e) { failures++; Say("FAIL  " + (e is HfsException ? e.Message : e.GetType().Name)); }
Say(failures == 0 ? "DONE: all passed" : $"DONE: {failures} failed");
log.Dispose();
return failures == 0 ? 0 : 1;
