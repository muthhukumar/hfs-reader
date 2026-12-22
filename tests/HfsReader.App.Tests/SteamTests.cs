using System.IO;
using Hfs.Core;
using HfsReader.Models;
using HfsReader.Services;
using ImageGen;
namespace HfsReader.App.Tests;

/// <summary>Uses a made-up Steam library, never the real one.</summary>
public sealed class SteamTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hfsr-steam-").FullName; private readonly HfsVolume _v; private string Lib => Path.Combine(_root, "steamapps");
    public SteamTests() { var d = new MemoryDevice(new byte[48 << 20]); HfsFormatter.Format(d); _v = HfsVolume.Open(d); _v.EnableEditing(); Directory.CreateDirectory(Path.Combine(Lib, "common")); }
    public void Dispose() { _v.Dispose(); Directory.Delete(_root, true); }

    private static string Manifest(string id, string name, string dir, int build = 1, int state = 4) => $"\"AppState\"\n{{\n\t\"appid\"\t\t\"{id}\"\n\t\"name\"\t\t\"{name}\"\n\t\"StateFlags\"\t\t\"{state}\"\n\t\"installdir\"\t\t\"{dir}\"\n\t\"SizeOnDisk\"\t\t\"5000\"\n\t\"buildid\"\t\t\"{build}\"\n\t\"InstalledDepots\"\n\t{{\n\t\t\"9\"\n\t\t{{\n\t\t\t\"name\"\t\t\"nested\"\n\t\t}}\n\t}}\n}}\n";
    private InstalledGame Game(int build = 1, int files = 70)
    {
        string g = Path.Combine(Lib, "common", "Test Game"); Directory.CreateDirectory(Path.Combine(g, "data", "empty")); var r = new Random(build);
        for (int i = 0; i < files; i++) { var b = new byte[r.Next(3000)]; r.NextBytes(b); File.WriteAllBytes(Path.Combine(g, "data", $"f{i}.bin"), b); }
        var big = new byte[3_000_000]; r.NextBytes(big); File.WriteAllBytes(Path.Combine(g, "game.pak"), big); File.WriteAllText(Path.Combine(Lib, "appmanifest_77.acf"), Manifest("77", "Test Game: Deluxe", "Test Game", build));
        return Steam.Installed([Lib]).Single();
    }
    private static Dictionary<string, string> Snapshot(string dir) => Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories).ToDictionary(p => Path.GetRelativePath(dir, p), p => Directory.Exists(p) ? "dir" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))) + File.GetLastWriteTimeUtc(p).ToString("s"));

    [Fact] public void BackUpUninstallRestore()
    {
        var g = Game(); var before = Snapshot(g.Folder); string manifest = File.ReadAllText(g.ManifestPath);
        Steam.Backup(_v, g, new("t")); Assert.True(_v.Check().IsHealthy); var b = Steam.Backups(_v).Single(); Assert.Equal(g.Info, b.Info);
        Assert.Throws<HfsException>(() => Steam.Restore(_v, b, [Lib], new("t"))); Assert.Equal(before, Snapshot(g.Folder)); // installed games are never touched
        Directory.Delete(g.Folder, true); File.Delete(g.ManifestPath);
        Steam.Restore(_v, b, [Lib], new("t")); Assert.Equal(before, Snapshot(g.Folder)); Assert.Equal(manifest, File.ReadAllText(g.ManifestPath)); Assert.Single(Directory.GetDirectories(Path.Combine(Lib, "common")));
    }

    [Fact] public void UpdateReplacesTheOldBackup()
    {
        Steam.Backup(_v, Game(1, 90), new("t")); long used = _v.UsedBytes; Directory.Delete(Path.Combine(Lib, "common", "Test Game"), true);
        var g = Game(2, 40); Steam.Backup(_v, g, new("t")); var b = Steam.Backups(_v).Single(); Assert.Equal(2, b.Info.Build); Assert.True(_v.Check().IsHealthy); Assert.True(_v.UsedBytes <= used);
        Assert.Equal(40, _v.List(_v.Lookup(b.Folder.Id, "data")!.Id).Count(e => !e.IsFolder)); Assert.Single(_v.List(b.Folder.ParentId));
    }

    [Fact] public void FailedOrStoppedBackupKeepsTheOldOne()
    {
        Steam.Backup(_v, Game(1), new("t")); var g = Game(2); long free = _v.FreeBytes;
        var t = new Transfer("t"); t.Cancel(); Assert.ThrowsAny<OperationCanceledException>(() => Steam.Backup(_v, g, t));
        using (new FileStream(Path.Combine(g.Folder, "game.pak"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Throws<HfsException>(() => Steam.Backup(_v, g, new("t")));
        var b = Steam.Backups(_v).Single(); Assert.Equal(1, b.Info.Build); Assert.Single(_v.List(b.Folder.ParentId)); Assert.Equal(free, _v.FreeBytes); Assert.True(_v.Check().IsHealthy);
    }

    [Fact] public void StoppedRestoreLeavesNothingBehind()
    {
        var g = Game(); Steam.Backup(_v, g, new("t")); Directory.Delete(g.Folder, true); File.Delete(g.ManifestPath);
        var t = new Transfer("t"); t.Cancel(); Assert.ThrowsAny<OperationCanceledException>(() => Steam.Restore(_v, Steam.Backups(_v).Single(), [Lib], t));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Lib, "common"))); Assert.False(File.Exists(g.ManifestPath));
    }

    [Fact] public void RestoreDoesNotMixWithLeftoverFiles()
    {
        var g = Game(); Steam.Backup(_v, g, new("t")); File.Delete(g.ManifestPath); var before = Snapshot(g.Folder);
        Assert.Throws<HfsException>(() => Steam.Restore(_v, Steam.Backups(_v).Single(), [Lib], new("t"))); Assert.Equal(before, Snapshot(g.Folder));
    }

    [Theory] [InlineData("..")] [InlineData("..\\\\..\\\\Windows")] [InlineData("C:\\\\x")] [InlineData("a/b")] [InlineData("")]
    public void UnsafeFolderNamesAreIgnored(string dir) => Assert.Null(SteamManifest.Parse(Manifest("5", "x", dir)));

    [Fact] public void UpdatingGamesAreNotBackedUp() { var g = Game(); File.WriteAllText(g.ManifestPath, Manifest("77", "x", "Test Game", 1, 1026)); Assert.Throws<HfsException>(() => Steam.Backup(_v, g, new("t"))); Assert.Empty(Steam.Backups(_v)); }

    [Fact] public void FindsEveryLibrary()
    {
        string other = Path.Combine(_root, "Other"); Directory.CreateDirectory(Path.Combine(other, "steamapps"));
        File.WriteAllText(Path.Combine(Lib, "libraryfolders.vdf"), $"\"libraryfolders\"\n{{\n\"0\"\n{{\n\"path\" \"{_root.Replace("\\", "\\\\")}\"\n}}\n\"1\"\n{{\n\"path\" \"{other.Replace("\\", "\\\\")}\"\n}}\n\"2\" {{ \"path\" \"Q:\\\\gone\" }}\n}}");
        Assert.Equal([Lib, Path.Combine(other, "steamapps")], Steam.Libraries(_root));
    }

    [Fact] public void CopyMadeByHandBecomesABackup()
    {
        var g = Game(); var games = _v.CreateFolder(2, "games"); _v.CreateFolder(_v.CreateFolder(2, "Other").Id, "Test Game"); // same name, but not the game
        Assert.Empty(Steam.FindCopies(_v, [g]));
        Copier.ToDrive(_v, games.Id, [g.Folder], new("t"), (_, _) => Conflict.Cancel); var copy = Steam.FindCopies(_v, [g]).Values.Single(); Assert.Equal(games.Id, copy.ParentId); uint pak = _v.Lookup(copy.Id, "game.pak")!.Id;
        // The copy is incomplete, partly outdated, and has something of the user's own in it.
        var data = _v.Lookup(copy.Id, "data")!; _v.DeletePermanently(_v.Lookup(data.Id, "f3.bin")!.Id); _v.ReplaceFile(_v.Lookup(data.Id, "f4.bin")!.Id, new MemoryStream([9]), 1); _v.CreateFile(copy.Id, "my notes.txt", new MemoryStream([1]), 1);
        var t = new Transfer("t"); t.Cancel(); Assert.ThrowsAny<OperationCanceledException>(() => Steam.Adopt(_v, g, copy, t)); Assert.Equal(copy.Id, Steam.FindCopies(_v, [g]).Values.Single().Id);
        Steam.Adopt(_v, g, copy, new("t")); Assert.True(_v.Check().IsHealthy); Assert.Empty(_v.List(games.Id)); var b = Steam.Backups(_v).Single(); Assert.Equal(copy.Id, b.Folder.Id); Assert.Equal(pak, _v.Lookup(copy.Id, "game.pak")!.Id);
        var before = Snapshot(g.Folder); Directory.Delete(g.Folder, true); File.Delete(g.ManifestPath); Steam.Restore(_v, b, [Lib], new("t"));
        var after = Snapshot(g.Folder); Assert.True(after.Remove("my notes.txt")); Assert.Equal(before, after);
    }
}
