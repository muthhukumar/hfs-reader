using System.Globalization;
using System.IO;
using System.Text;
using Hfs.Core;
using HfsReader.Models;

namespace HfsReader.Services;

/// <summary>What a Steam "appmanifest" file says about one game.</summary>
public sealed record SteamManifest(string AppId, string Name, string Folder, long Size, long Build, bool IsReady)
{
    public string FileName => $"appmanifest_{AppId}.acf";

    /// <summary>Returns null for anything unusable. The folder name later becomes part of a path, so it must be a plain name.</summary>
    public static SteamManifest? Parse(string text)
    {
        var v = Vdf.Read(text).Where(x => x.Depth == 1).GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
        string id = v.GetValueOrDefault("appid", ""), folder = v.GetValueOrDefault("installdir", ""), name = v.GetValueOrDefault("name", "");
        if (id.Length is 0 or > 10 || !id.All(char.IsAsciiDigit)) return null;
        if (folder.Length == 0 || folder != folder.Trim() || folder.EndsWith('.') || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        long N(string k) => long.TryParse(v.GetValueOrDefault(k), NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : 0;
        return new(id, name.Length > 0 ? name : folder, folder, N("SizeOnDisk"), N("buildid"), N("StateFlags") == 4);
    }
}
public sealed record InstalledGame(SteamManifest Info, string Library)
{
    public string Folder => Path.Combine(Library, "common", Info.Folder);
    public string ManifestPath => Path.Combine(Library, Info.FileName);
}
public sealed record GameBackup(SteamManifest Info, HfsEntry Manifest, HfsEntry Folder);

/// <summary>Reads Valve's nested "key" "value" text format.</summary>
public static class Vdf
{
    public static IEnumerable<(int Depth, string Key, string Value)> Read(string s)
    {
        int i = 0, depth = 0; string? key = null;
        while (i < s.Length)
        {
            char c = s[i++];
            if (c == '{') { depth++; key = null; }
            else if (c == '}') { depth--; key = null; }
            else if (c == '/' && i < s.Length && s[i] == '/') { while (i < s.Length && s[i] != '\n') i++; }
            else if (c == '"')
            {
                var b = new StringBuilder();
                while (i < s.Length && s[i] != '"') { if (s[i] == '\\' && i + 1 < s.Length) { i++; b.Append(s[i] switch { 'n' => '\n', 't' => '\t', var x => x }); } else b.Append(s[i]); i++; }
                i++;
                if (key == null) key = b.ToString(); else { yield return (depth, key, b.ToString()); key = null; }
            }
        }
    }
}

/// <summary>Finds installed Steam games, and backs them up to and restores them from a Mac drive.</summary>
public static class Steam
{
    public const string BackupFolder = "Steam Games";
    private const string Partial = ".hfsr-partial", Old = ".hfsr-old", Redistributables = "228980";
    private static readonly AskConflict NoConflicts = (n, _) => throw new HfsException($"“{n}” appeared while the game was being copied. Try again.");

    // ---- on this PC ----

    public static string? FindRoot()
    {
        string? p = Environment.GetEnvironmentVariable("HFSREADER_TEST_STEAM") ?? Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        return p != null && Directory.Exists(p) ? Path.GetFullPath(p) : null;
    }

    /// <summary>The "steamapps" folder of every Steam library on this PC.</summary>
    public static List<string> Libraries(string root)
    {
        var found = new List<string> { root };
        try { found.AddRange(Vdf.Read(File.ReadAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"))).Where(x => x.Key.Equals("path", StringComparison.OrdinalIgnoreCase)).Select(x => x.Value)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return found.Where(Path.IsPathFullyQualified).Select(p => Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)), "steamapps")).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToList();
    }

    public static List<InstalledGame> Installed(IEnumerable<string> libraries)
    {
        var games = new List<InstalledGame>();
        foreach (string lib in libraries)
            foreach (string f in Directory.EnumerateFiles(lib, "appmanifest_*.acf"))
                if (ReadManifest(f) is { } m && m.AppId != Redistributables && Directory.Exists(Path.Combine(lib, "common", m.Folder))) games.Add(new(m, lib));
        return games;
    }
    private static SteamManifest? ReadManifest(string path) { try { return SteamManifest.Parse(File.ReadAllText(path)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } }

    /// <summary>Artwork Steam already keeps on this PC, if any.</summary>
    public static string? Artwork(string? root, string appId)
    {
        if (root == null) return null;
        try
        {
            string cache = Path.Combine(root, "appcache", "librarycache"), dir = Path.Combine(cache, appId), flat = Path.Combine(cache, appId + "_header.jpg");
            if (File.Exists(flat)) return flat;
            return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*header*.jpg", SearchOption.AllDirectories).FirstOrDefault() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- on the drive: laid out like a Steam library, so it is usable without this app ----

    private static (HfsEntry Apps, HfsEntry Common)? Places(HfsVolume v) =>
        v.Lookup(2, BackupFolder) is { IsFolder: true } top && v.Lookup(top.ContentId, "steamapps") is { IsFolder: true } apps && v.Lookup(apps.ContentId, "common") is { IsFolder: true } common ? (apps, common) : null;

    public static List<GameBackup> Backups(HfsVolume v)
    {
        var l = new List<GameBackup>(); if (Places(v) is not { } at) return l;
        foreach (var f in v.List(at.Apps.ContentId))
            if (!f.IsFolder && f.Size < 4 << 20 && f.Name.StartsWith("appmanifest_", StringComparison.Ordinal) && f.Name.EndsWith(".acf", StringComparison.Ordinal) && SteamManifest.Parse(Encoding.UTF8.GetString(ReadAll(v, f))) is { } m && m.FileName == f.Name && v.Lookup(at.Common.ContentId, m.Folder) is { IsFolder: true } dir) l.Add(new(m, f, dir));
        return l;
    }
    private static byte[] ReadAll(HfsVolume v, HfsEntry e) { using var s = v.OpenRead(e); var b = new byte[e.Size]; s.ReadExactly(b); return b; }
    private static HfsEntry Folder(HfsVolume v, uint parent, string name) => v.Lookup(parent, name) is { } e ? e.IsFolder ? e : throw new HfsException($"A file named “{name}” on the drive is in the way of the backup folder.") : v.CreateFolder(parent, name);

    /// <summary>Looks for game folders the user copied to the drive by hand, up to a few folders deep.</summary>
    public static Dictionary<string, HfsEntry> FindCopies(HfsVolume v, IReadOnlyList<InstalledGame> games)
    {
        var found = new Dictionary<string, HfsEntry>(); var next = new Queue<(uint Folder, int Depth)>([(2u, 0)]); int looked = 0;
        while (found.Count < games.Count && looked++ < 5000 && next.TryDequeue(out var at))
        {
            foreach (var g in games)
                if (!found.ContainsKey(g.Info.AppId) && v.Lookup(at.Folder, g.Info.Folder) is { IsFolder: true } f && LooksLike(v, f, g)) found[g.Info.AppId] = f;
            if (at.Depth == 4) continue;
            foreach (var e in v.List(at.Folder)) if (e.IsFolder && !e.IsHidden && !e.Name.StartsWith('.') && !(at.Folder == 2 && e.Name == BackupFolder) && !found.Values.Any(f => f.Id == e.Id)) next.Enqueue((e.ContentId, at.Depth + 1));
        }
        return found;
    }
    // The same name isn't enough: most of the game's top-level items must be there too.
    private static bool LooksLike(HfsVolume v, HfsEntry folder, InstalledGame g)
    {
        try { var top = new DirectoryInfo(g.Folder).GetFileSystemInfos(); return top.Length > 0 && top.Count(i => v.Lookup(folder.ContentId, i.Name) is { } e && e.IsFolder == i is DirectoryInfo) * 2 >= top.Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Turns a copy made by hand into a backup: brings it up to date, then moves it into place. Nothing in it is deleted.</summary>
    public static void Adopt(HfsVolume v, InstalledGame g, HfsEntry copy, Transfer t)
    {
        byte[] manifest = File.ReadAllBytes(g.ManifestPath); var info = SteamManifest.Parse(Encoding.UTF8.GetString(manifest));
        if (info is not { IsReady: true }) throw new HfsException($"Steam is still installing or updating “{g.Info.Name}”. Let it finish, then try again.");
        var apps = Folder(v, Folder(v, 2, BackupFolder).ContentId, "steamapps"); uint common = Folder(v, apps.ContentId, "common").ContentId;
        if (v.Lookup(common, info.Folder) != null) throw new HfsException($"The “{BackupFolder}” folder already has something named “{info.Folder}”. Move it elsewhere, then try again.");
        static bool Same(HfsEntry e, FileInfo f) => e.Size == f.Length && e.Modified is { } m && Math.Abs((m - f.LastWriteTimeUtc).TotalSeconds) < 2;
        var r = Copier.ToDrive(v, copy.ContentId, Directory.GetFileSystemEntries(g.Folder), t, (_, _) => Conflict.Replace, Same);
        if (r.Problems.Count > 0) throw new HfsException($"The copy of “{info.Name}” couldn't be completed. Close the game and try again.\n\n{string.Join("\n", r.Problems.Take(4))}");
        if (ReadManifest(g.ManifestPath) != info) throw new HfsException($"Steam changed “{info.Name}” during the backup. Try again once it has finished updating.");
        v.Move(copy.Id, common, info.Folder);
        if (v.Lookup(apps.ContentId, info.FileName) is { } old) v.ReplaceFile(old.Id, new MemoryStream(manifest), manifest.Length); else v.CreateFile(apps.ContentId, info.FileName, new MemoryStream(manifest), manifest.Length);
    }

    /// <summary>Copies a game to the drive. An existing backup is replaced only after the new one is complete.</summary>
    public static void Backup(HfsVolume v, InstalledGame g, Transfer t)
    {
        byte[] manifest = File.ReadAllBytes(g.ManifestPath); var info = SteamManifest.Parse(Encoding.UTF8.GetString(manifest));
        if (info is not { IsReady: true }) throw new HfsException($"Steam is still installing or updating “{g.Info.Name}”. Let it finish, then try again.");
        var apps = Folder(v, Folder(v, 2, BackupFolder).ContentId, "steamapps"); uint common = Folder(v, apps.ContentId, "common").ContentId; string name = info.Folder;
        // Tidy up after an earlier backup that was interrupted.
        if (v.Lookup(common, name + Partial) is { } p) v.DeletePermanently(p.Id, null, t.Token);
        if (v.Lookup(common, name + Old) is { } o) { if (v.Lookup(common, name) == null) v.Rename(o.Id, name); else v.DeletePermanently(o.Id, null, t.Token); }

        var fresh = v.CreateFolder(common, name + Partial, Directory.GetCreationTimeUtc(g.Folder), Directory.GetLastWriteTimeUtc(g.Folder));
        try
        {
            var r = Copier.ToDrive(v, fresh.ContentId, Directory.GetFileSystemEntries(g.Folder), t, NoConflicts);
            if (r.Problems.Count > 0) throw new HfsException($"“{info.Name}” wasn't backed up, because some files couldn't be read. Close the game and try again.\n\n{string.Join("\n", r.Problems.Take(4))}");
            if (!File.Exists(g.ManifestPath) || !File.ReadAllBytes(g.ManifestPath).AsSpan().SequenceEqual(manifest) && ReadManifest(g.ManifestPath) != info) throw new HfsException($"Steam changed “{info.Name}” during the backup. Try again once it has finished updating.");
        }
        catch { if (v.IsEditable) v.DeletePermanently(fresh.Id); throw; }

        t.Detail = "Finishing…";
        var before = v.Lookup(common, name); if (before != null) v.Rename(before.Id, name + Old);
        v.Rename(fresh.Id, name);
        if (v.Lookup(apps.ContentId, info.FileName) is { } m) v.ReplaceFile(m.Id, new MemoryStream(manifest), manifest.Length); else v.CreateFile(apps.ContentId, info.FileName, new MemoryStream(manifest), manifest.Length);
        if (before != null) v.DeletePermanently(before.Id);
    }

    /// <summary>Puts a backed-up game into the Steam library with the most free space. Never touches a game that is already there.</summary>
    public static string Restore(HfsVolume v, GameBackup b, IReadOnlyList<string> libraries, Transfer t)
    {
        if (libraries.Count == 0) throw new HfsException("Steam wasn't found on this PC. Install it and start it once, then try again.");
        string lib = libraries.OrderByDescending(l => { try { return new DriveInfo(Path.GetPathRoot(l)!).AvailableFreeSpace; } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return -1; } }).First();
        if (libraries.Any(l => File.Exists(Path.Combine(l, b.Info.FileName)))) throw new HfsException($"“{b.Info.Name}” is already installed. Uninstall it in Steam first if you want the backed-up version.");
        string target = Path.Combine(lib, "common", b.Info.Folder), partial = target + Partial, manifest = Path.Combine(lib, b.Info.FileName);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) throw new HfsException($"Steam's folder already has files for “{b.Info.Name}”. Move or delete this folder first, then try again:\n\n{target}");
        if (Directory.Exists(partial)) Directory.Delete(partial, true);
        Directory.CreateDirectory(partial);
        try
        {
            var r = Copier.ToPc(v, v.List(b.Folder.ContentId), partial, t, NoConflicts);
            if (r.Problems.Count + r.Skipped > 0) throw new HfsException($"“{b.Info.Name}” wasn't restored, because some files couldn't be copied.\n\n{string.Join("\n", r.Problems.Take(4))}");
            if (Directory.Exists(target)) Directory.Delete(target); // empty, checked above
            Directory.Move(partial, target);
        }
        catch { try { if (Directory.Exists(partial)) Directory.Delete(partial, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } throw; }
        File.WriteAllBytes(manifest, ReadAll(v, b.Manifest)); // last, so Steam never sees a half-restored game
        return lib;
    }
}
