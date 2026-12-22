using Hfs.Core;
using HfsReader.Helper;

/// <summary>
/// Exercises the admin helper end to end. Writes go only to the attached virtual disk, which must be under 1 GB;
/// any other HFS+ drive is opened read-only and reported as counts.
/// </summary>
internal static class HelperTest
{
    public static int Run(int vhdDisk, string outPath)
    {
        using var log = new StreamWriter(outPath) { AutoFlush = true }; int failed = 0;
        void Expect(bool ok, string what) { if (!ok) failed++; log.WriteLine((ok ? "PASS  " : "FAIL  ") + what); }
        bool Refused(Action a) { try { a(); return false; } catch (HfsException) { return true; } }
        static byte[] Data(int n, int s) { var b = new byte[n]; new Random(s).NextBytes(b); return b; }
        try
        {
            using var client = new HelperClient(); var all = DiskScanner.Find(); var virt = all.Single(p => p.Disk == vhdDisk);
            if (virt.Length > 1L << 30) { log.WriteLine("FAIL  not the virtual disk; nothing was written"); return 1; }
            var dev = client.Open(virt);
            Expect(Refused(() => dev.Write(1 << 20, new byte[512])), "virtual disk: write refused before editing is on");
            Expect(Refused(() => dev.Read(virt.Length - 512, new byte[1024])), "virtual disk: read past the partition refused");
            var v = HfsVolume.Open(dev); v.EnableEditing(); Expect(true, "virtual disk: editing enabled through the helper");
            Expect(Refused(() => dev.Write(virt.Length, new byte[512])) && Refused(() => dev.Write(-512, new byte[512])) && Refused(() => dev.Write(100, new byte[512])), "virtual disk: writes outside the partition or misaligned refused");
            var big = Data(40_000_003, 1); var dir = v.CreateFolder(2, "Écriture"); v.CreateFile(dir.Id, "big.bin", new MemoryStream(big), big.Length);
            for (int i = 0; i < 300; i++) v.CreateFile(dir.Id, $"f{i}", new MemoryStream(Data(i * 7, i)), i * 7);
            v.Rename(v.Lookup(dir.Id, "f7")!.Id, "renamed"); v.MoveToTrash(v.Lookup(dir.Id, "f8")!.Id); v.DeletePermanently(v.Lookup(dir.Id, "f9")!.Id);
            Expect(v.Check().IsHealthy, "virtual disk: healthy after 300+ raw writes"); v.Dispose();
            v = HfsVolume.Open(client.Open(virt)); using (var s = v.OpenRead(v.Lookup(v.Lookup(2, "Écriture")!.Id, "big.bin")!)) { var m = new MemoryStream(); s.CopyTo(m); Expect(m.ToArray().AsSpan().SequenceEqual(big), "virtual disk: 40 MB file identical after reopening"); }
            Expect(v.CleanlyEjected && v.Check().IsHealthy && v.List(v.Lookup(2, "Écriture")!.Id).Count == 299, "virtual disk: clean and complete after reopening"); v.Dispose();

            foreach (var p in all.Where(p => p.Disk != vhdDisk && p.IsRemovable && p.Format == MacFormat.Hfs))
            {
                using var r = HfsVolume.Open(client.Open(p)); var c = r.Check(); // read-only: editing is never enabled here
                Expect(c.IsHealthy && r.CleanlyEjected, $"real drive, read-only through the helper: healthy, {c.Facts["files"]:N0} files");
            }
        }
        catch (Exception e) { failed++; log.WriteLine("FAIL  " + e.GetType().Name + (e is HfsException ? ": " + System.Text.RegularExpressions.Regex.Replace(e.Message, "“[^”]*”", "“…”") : "") + "\n" + e.StackTrace); }
        log.WriteLine(failed == 0 ? "DONE: all passed" : $"DONE: {failed} failed"); return failed;
    }
}
