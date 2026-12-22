using System.Diagnostics;
using System.IO;
using Hfs.Core;
using HfsReader.Models;

namespace HfsReader.Services;

/// <summary>A drive file opened in a Windows program through a temporary copy.</summary>
public sealed class OpenedFile { public required HfsVolume Volume; public required uint Id; public required string Path, Name; public DateTime Stamp; public bool Announced; }

/// <summary>Makes temporary copies, opens them, and notices when a program saves changes.</summary>
public sealed class OpenFiles : IDisposable
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "HFS Reader");
    private readonly string _session = Path.Combine(Root, $"{Environment.ProcessId}-{DateTime.UtcNow.Ticks}");
    private readonly List<OpenedFile> _files = []; private int _next; private readonly System.Windows.Threading.DispatcherTimer _timer;
    public event Action<OpenedFile>? Changed;

    public OpenFiles()
    {
        CleanOld();
        _timer = new() { Interval = TimeSpan.FromSeconds(1) }; _timer.Tick += (_, _) => Poll(); _timer.Start();
    }

    public async Task Open(EntryItem item, Transfer t)
    {
        if (item.Type == FileType.Program) throw new HfsException("For safety, programs and scripts don't run from the drive. Copy the file to your PC first.");
        if (_files.FirstOrDefault(f => f.Volume == item.Volume && f.Id == item.Entry.ContentId && File.Exists(f.Path)) is not { } known)
        {
            string dir = Path.Combine(_session, (_next++).ToString()), path = Path.Combine(dir, HfsText.ToWindowsName(item.Entry.DiskName));
            await Task.Run(() =>
            {
                Directory.CreateDirectory(dir);
                if (new DriveInfo(Path.GetPathRoot(dir)!).AvailableFreeSpace < item.Entry.Size + 100_000_000) throw new HfsException("Your PC doesn't have enough free space to open this file.");
                using var s = item.Volume.OpenRead(item.Entry); using var d = File.Create(path); var buf = new byte[1 << 20]; int n; long done = 0;
                while ((n = s.Read(buf)) > 0) { t.Token.ThrowIfCancellationRequested(); d.Write(buf, 0, n); done += n; t.Report(done, item.Entry.Size); }
            }, t.Token);
            if (item.Entry.Modified is { Year: >= 1980 } m) File.SetLastWriteTimeUtc(path, m);
            known = new() { Volume = item.Volume, Id = item.Entry.ContentId, Path = path, Name = item.Name, Stamp = File.GetLastWriteTimeUtc(path) };
            File.WriteAllText(Path.Combine(dir, ".stamp"), known.Stamp.Ticks.ToString());
            _files.Add(known);
        }
        if (Environment.GetEnvironmentVariable("HFSREADER_TEST_NO_LAUNCH") == "1") return; // UI tests edit the copy themselves
        try { Process.Start(new ProcessStartInfo(known.Path) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1155) { Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {known.Path}"))?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) { }
    }

    private static bool IsModified(OpenedFile f) { try { return File.Exists(f.Path) && File.GetLastWriteTimeUtc(f.Path) != f.Stamp; } catch (IOException) { return false; } }
    private void Poll()
    {
        foreach (var f in _files.Where(f => !f.Announced && IsModified(f)).ToList())
        {
            try { using var s = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.Read); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; } // still being saved
            f.Announced = true; Changed?.Invoke(f);
        }
    }

    public bool HasUnsaved(HfsVolume? v = null) => _files.Any(f => (v == null || f.Volume == v) && IsModified(f));

    public void Update(OpenedFile f, Transfer t)
    {
        var stamp = File.GetLastWriteTimeUtc(f.Path);
        using (var s = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.Read)) { long len = s.Length; f.Volume.ReplaceFile(f.Id, s, len, stamp, new Copier.Direct(n => t.Report(n, len)), t.Token); }
        Settle(f, stamp);
    }
    /// <summary>Forgets a change the user chose not to save, until the file is saved again.</summary>
    public void Dismiss(OpenedFile f) { try { Settle(f, File.GetLastWriteTimeUtc(f.Path)); } catch (IOException) { } }
    private static void Settle(OpenedFile f, DateTime stamp) { f.Stamp = stamp; f.Announced = false; try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(f.Path)!, ".stamp"), stamp.Ticks.ToString()); } catch (IOException) { } }
    /// <summary>Drops a closed drive's files and deletes their temporary copies, except any still open or edited without saving back.</summary>
    public void Forget(HfsVolume v)
    {
        foreach (var f in _files.Where(f => f.Volume == v && !IsModified(f))) { try { Directory.Delete(Path.GetDirectoryName(f.Path)!, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        _files.RemoveAll(f => f.Volume == v);
    }

    /// <summary>Removes copies left by a crashed run, but keeps any that were edited and never saved back.</summary>
    private static void CleanOld()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var s in Directory.GetDirectories(Root))
            {
                if (int.TryParse(Path.GetFileName(s).Split('-')[0], out int pid) && Running(pid)) continue;
                CleanSession(s);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        static bool Running(int pid) { try { using var p = Process.GetProcessById(pid); return p.ProcessName == Process.GetCurrentProcess().ProcessName; } catch (ArgumentException) { return false; } }
    }
    private static void CleanSession(string session)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(session))
            {
                string mark = Path.Combine(dir, ".stamp"); long.TryParse(File.Exists(mark) ? File.ReadAllText(mark) : "0", out long ticks);
                if (ticks != 0 && Directory.GetFiles(dir).Any(f => f != mark && File.GetLastWriteTimeUtc(f).Ticks != ticks)) continue;
                try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (!Directory.EnumerateFileSystemEntries(session).Any()) Directory.Delete(session);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    public void Dispose() { _timer.Stop(); if (Directory.Exists(_session)) CleanSession(_session); }
}
