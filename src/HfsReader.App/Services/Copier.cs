using System.IO;
using Hfs.Core;
using HfsReader.Models;

namespace HfsReader.Services;

public enum Conflict { Replace, KeepBoth, Skip, Cancel }
public delegate Conflict AskConflict(string name, bool toDrive);

public sealed class CopyResult { public int Copied, Skipped; public List<string> Problems { get; } = []; }

/// <summary>Copies files and folders between the Mac volume and Windows.</summary>
public static class Copier
{
    private sealed class Counter(Transfer t, long total) { public long Done; public void Add(long n) { Done += n; t.Report(Done, total); } }

    // ---- drive to PC ----

    private sealed record OutItem(HfsEntry Entry, string Target);

    public static CopyResult ToPc(HfsVolume vol, IEnumerable<HfsEntry> entries, string folder, Transfer t, AskConflict ask)
    {
        var res = new CopyResult(); var files = new List<OutItem>(); var dirs = new List<OutItem>(); long total = 0;
        void Scan(HfsEntry e, string dir, HashSet<string> taken, int depth)
        {
            t.Token.ThrowIfCancellationRequested();
            if (depth > 200) { res.Problems.Add($"{e.Name}: nested too deeply"); return; }
            if (e.Kind == EntryKind.Symlink) { res.Skipped++; return; }
            string name = HfsText.ToWindowsName(e.DiskName), unique = name; // Mac names can collide once made Windows-safe
            for (int i = 2; !taken.Add(unique); i++) unique = Numbered(name, i);
            string target = Path.Combine(dir, unique);
            if (!e.IsFolder) { files.Add(new(e, target)); total += e.Size; return; }
            dirs.Add(new(e, target)); var inner = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in vol.List(e.ContentId)) Scan(c, target, inner, depth + 1);
        }
        var top = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries) Scan(e, folder, top, 0);
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\") && new DriveInfo(root).AvailableFreeSpace < total) throw new HfsException($"There isn't enough space on {root} for these files ({Format.Bytes(total)} needed).");
        var count = new Counter(t, total); var buf = new byte[1 << 20];
        foreach (var d in dirs) Directory.CreateDirectory(d.Target);
        foreach (var f in files)
        {
            t.Token.ThrowIfCancellationRequested();
            string target = f.Target;
            if (File.Exists(target) || Directory.Exists(target))
                switch (Directory.Exists(target) ? Conflict.KeepBoth : ask(Path.GetFileName(target), false))
                {
                    case Conflict.Skip: res.Skipped++; count.Add(f.Entry.Size); continue;
                    case Conflict.Cancel: throw new OperationCanceledException();
                    case Conflict.KeepBoth: target = UnusedPath(target); break;
                }
            string partial = Path.Combine(Path.GetDirectoryName(target)!, "~hfsr-" + Guid.NewGuid().ToString("N")[..8] + ".partial"); long before = count.Done;
            try
            {
                using (var src = vol.OpenRead(f.Entry)) using (var dst = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan))
                {
                    if (f.Entry.Size > 0) dst.SetLength(f.Entry.Size);
                    long written = 0; int n;
                    while ((n = src.Read(buf)) > 0) { t.Token.ThrowIfCancellationRequested(); dst.Write(buf, 0, n); written += n; count.Add(n); }
                    if (written != f.Entry.Size) throw new HfsException("the file is shorter than expected");
                }
                SetTimes(partial, f.Entry, false); File.Move(partial, target, true); res.Copied++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                TryDelete(partial); if (e is IOException && (e.HResult & 0xFFFF) is 112 or 39) throw new HfsException("The PC ran out of disk space.");
                res.Problems.Add($"{f.Entry.Name}: {e.Message}"); count.Done = before; count.Add(f.Entry.Size);
            }
            catch { TryDelete(partial); throw; }
        }
        foreach (var d in Enumerable.Reverse(dirs)) SetTimes(d.Target, d.Entry, true);
        t.Report(total, total, true);
        return res;
    }

    private static void SetTimes(string path, HfsEntry e, bool dir)
    {
        try
        {
            if (e.Created is { } c && c.Year >= 1980) { if (dir) Directory.SetCreationTimeUtc(path, c); else File.SetCreationTimeUtc(path, c); }
            if (e.Modified is { } m && m.Year >= 1980) { if (dir) Directory.SetLastWriteTimeUtc(path, m); else File.SetLastWriteTimeUtc(path, m); }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
    private static void TryDelete(string p) { try { File.Delete(p); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    private static string Numbered(string name, int i) => $"{Path.GetFileNameWithoutExtension(name)} {i}{Path.GetExtension(name)}";
    private static string UnusedPath(string p) { for (int i = 2; ; i++) { string q = Path.Combine(Path.GetDirectoryName(p)!, Numbered(Path.GetFileName(p), i)); if (!File.Exists(q) && !Directory.Exists(q)) return q; } }

    // ---- PC to drive ----

    /// <param name="same">When given, files it accepts are left as they are, so only differences are copied.</param>
    public static CopyResult ToDrive(HfsVolume vol, uint folder, IReadOnlyList<string> paths, Transfer t, AskConflict ask, Func<HfsEntry, FileInfo, bool>? same = null)
    {
        var res = new CopyResult(); long total = 0;
        static bool Skip(FileSystemInfo i) => (i.Attributes & FileAttributes.ReparsePoint) != 0 && i.LinkTarget != null;
        void Measure(string p)
        {
            t.Token.ThrowIfCancellationRequested();
            if (Directory.Exists(p)) { try { foreach (var i in new DirectoryInfo(p).EnumerateFileSystemInfos()) if (!Skip(i)) { if (i is FileInfo f) total += f.Length; else Measure(i.FullName); } } catch (UnauthorizedAccessException) { } }
            else total += new FileInfo(p).Length;
        }
        foreach (var p in paths) Measure(p);
        if (same == null && total > vol.FreeBytes) throw new HfsException($"There isn't enough free space on the drive ({Format.Bytes(total)} needed, {Format.Bytes(vol.FreeBytes)} free).");
        var count = new Counter(t, total);

        // Small files are written in groups, because each separate step makes the drive wait for its disk several times.
        var small = new List<(NewFile File, FileInfo From)>(); long smallBytes = 0;
        void Flush()
        {
            if (small.Count == 0) return;
            var batch = small.ToList(); small.Clear(); smallBytes = 0;
            try { vol.CreateFiles(batch.Select(b => b.File).ToList(), t.Token); res.Copied += batch.Count; foreach (var b in batch) count.Add(b.File.Data.Length); }
            catch (HfsException) when (vol.IsEditable)
            {
                foreach (var (f, from) in batch) // one bad file must not stop the others
                    try { vol.CreateFile(f.Parent, f.Name, new MemoryStream(f.Data), f.Data.Length, f.Created, f.Modified, null, t.Token); res.Copied++; count.Add(f.Data.Length); }
                    catch (HfsException e) when (vol.IsEditable) { res.Problems.Add($"{from.Name}: {e.Message}"); count.Add(f.Data.Length); }
            }
        }

        void Add(FileSystemInfo i, uint parent)
        {
            t.Token.ThrowIfCancellationRequested();
            if (Skip(i)) { res.Skipped++; return; }
            string name = i.Name; var there = vol.Lookup(parent, name);
            if (i is DirectoryInfo d)
            {
                if (there is { IsFolder: false }) { name = vol.UnusedName(parent, name); there = null; }
                var made = there ?? vol.CreateFolder(parent, name, d.CreationTimeUtc, d.LastWriteTimeUtc);
                FileSystemInfo[] kids; try { kids = d.GetFileSystemInfos(); } catch (UnauthorizedAccessException) { res.Problems.Add($"{d.Name}: Windows denied access"); return; }
                foreach (var k in kids) Add(k, made.ContentId);
                return;
            }
            var f = (FileInfo)i; long before = count.Done; uint? replace = null;
            if (there is { IsFolder: false } && same?.Invoke(there, f) == true) { count.Add(f.Length); return; }
            if (there != null)
                switch (there.IsFolder ? Conflict.KeepBoth : ask(name, true))
                {
                    case Conflict.Skip: res.Skipped++; count.Add(f.Length); return;
                    case Conflict.Cancel: throw new OperationCanceledException();
                    case Conflict.KeepBoth: name = vol.UnusedName(parent, name); break;
                    case Conflict.Replace: replace = there.Id; break;
                }
            try
            {
                using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan); long last = 0;
                if (replace == null && s.Length <= 256 << 10)
                {
                    var data = new byte[s.Length]; s.ReadExactly(data); small.Add((new(parent, name, data, f.CreationTimeUtc, f.LastWriteTimeUtc), f)); smallBytes += data.Length;
                    if (small.Count == 32 || smallBytes > 4 << 20) Flush();
                    return;
                }
                var progress = new Direct(n => { count.Add(n - last); last = n; });
                if (replace is { } id) vol.ReplaceFile(id, s, s.Length, f.LastWriteTimeUtc, progress, t.Token);
                else vol.CreateFile(parent, name, s, s.Length, f.CreationTimeUtc, f.LastWriteTimeUtc, progress, t.Token);
                res.Copied++;
            }
            catch (Exception e) when (vol.IsEditable && e is IOException or UnauthorizedAccessException) { res.Problems.Add($"{f.Name}: {e.Message}"); count.Done = before; count.Add(f.Length); }
        }
        foreach (var p in paths) Add(Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p), folder);
        Flush();
        t.Report(total, total, true);
        return res;
    }
    public sealed class Direct(Action<long> a) : IProgress<long> { public void Report(long v) => a(v); }
}
