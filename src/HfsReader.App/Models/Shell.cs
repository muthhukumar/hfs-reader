using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Hfs.Core;
using HfsReader.Helper;
using HfsReader.Services;
using HfsReader.Views;

namespace HfsReader.Models;

/// <summary>A Mac drive or disk image listed in the sidebar.</summary>
public sealed class DriveItem : Observable
{
    public MacPartition? Partition; public string? ImagePath; public HfsVolume? Volume;
    private string _name = "", _detail = ""; private bool _open, _active; private double _used;
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public bool IsOpen { get => _open; set => Set(ref _open, value); }
    public bool IsActive { get => _active; set => Set(ref _active, value); }
    public double Used { get => _used; set => Set(ref _used, value); }
    public string IconKey => ImagePath == null ? "IconDrive" : "IconDisc";
    public void RefreshSpace() { if (Volume == null) return; Used = (double)Volume.UsedBytes / Volume.TotalBytes; Detail = $"{Format.Bytes(Volume.FreeBytes)} free of {Format.Bytes(Volume.TotalBytes)}"; }
}
public sealed record Crumb(string Name, uint Id, bool IsLast);
public enum SortBy { Name, Modified, Size, Kind }

/// <summary>State and commands behind the main window.</summary>
public sealed class Shell : Observable
{
    private enum Place { Folder, Trash, Search, Steam }
    private readonly record struct Location(Place Place, uint Folder, string Query);
    private readonly Window _window; private readonly HelperClient _helper = new(); private readonly OpenFiles _opened;
    private readonly Stack<Location> _back = new(), _forward = new(); private Location _at; private CancellationTokenSource _loading = new(); private int _busyOps;
    private readonly DispatcherTimer _snackTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly Queue<OpenedFile> _changed = new(); private Func<Task>? _snackAction;

    public Shell(Window w)
    {
        _window = w; _opened = new OpenFiles(); _opened.Changed += f => { _changed.Enqueue(f); Raise(nameof(PendingSave)); Raise(nameof(HasPendingSave)); };
        _snackTimer.Tick += (_, _) => { _snackTimer.Stop(); Snack = null; };
    }

    public ObservableCollection<DriveItem> Drives { get; } = [];
    public ObservableCollection<Transfer> Transfers { get; } = [];
    private DriveItem? _drive; private List<EntryItem> _items = []; private List<Crumb> _crumbs = []; private bool _isLoading, _list = true; private string? _snack, _snackLabel; private string _status = "";
    public DriveItem? Drive { get => _drive; private set { if (_drive != null) _drive.IsActive = false; Set(ref _drive, value); if (value != null) value.IsActive = true; RaiseAll(); } }
    private HfsVolume Vol => _drive?.Volume ?? throw new HfsException("Open a drive first.");
    public bool HasDrive => _drive?.Volume != null;
    public List<EntryItem> Items { get => _items; private set { Set(ref _items, value); Raise(nameof(IsEmpty)); Raise(nameof(EmptyTitle)); Raise(nameof(EmptyText)); } }
    public List<Crumb> Crumbs { get => _crumbs; private set => Set(ref _crumbs, value); }
    public bool IsLoading { get => _isLoading; private set { Set(ref _isLoading, value); Raise(nameof(IsEmpty)); Raise(nameof(NoGames)); } }
    public bool IsList { get => _list; set { if (Set(ref _list, value)) Raise(nameof(IsGrid)); } }
    public bool IsGrid { get => !_list; set => IsList = !value; }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string? Snack { get => _snack; private set => Set(ref _snack, value); }
    public string? SnackLabel { get => _snackLabel; private set { Set(ref _snackLabel, value); Raise(nameof(HasSnackAction)); } }
    public bool HasSnackAction => _snackLabel != null;
    public bool IsTrash => HasDrive && _at.Place == Place.Trash;
    public bool IsSearch => HasDrive && _at.Place == Place.Search;
    public bool IsSteam => HasDrive && _at.Place == Place.Steam; public bool IsFiles => HasDrive && _at.Place != Place.Steam;
    public bool IsFolderView => HasDrive && _at.Place == Place.Folder;
    public bool IsEditing => _drive?.Volume?.IsEditable == true;
    public bool CanEditHere => IsEditing && IsFolderView;
    public bool CanGoBack => HasDrive && _back.Count > 0; public bool CanGoForward => HasDrive && _forward.Count > 0; public bool CanGoUp => IsFolderView && _at.Folder != 2 || IsTrash || IsSearch || IsSteam;
    public string EditTip => _drive?.Volume?.EditBlocker ?? (IsEditing ? "Changes can be made to this drive" : "This drive is protected from changes");
    public uint Folder => _at.Folder;
    public bool IsEmpty => IsFiles && !IsLoading && Items.Count == 0;
    public string EmptyTitle => _at.Place switch { Place.Trash => "The trash is empty", Place.Search => $"No matches for “{_at.Query}”", _ => "This folder is empty" };
    public string EmptyText => _at.Place switch { Place.Trash => "Items you delete here can be restored until you empty the trash.", Place.Search => "Try fewer letters or a different word.", _ => "Drop files or folders here to add them." };
    public string? PendingSave => _changed.TryPeek(out var f) ? $"“{f.Name}” was changed in another program." : null;
    public bool HasPendingSave => _changed.Count > 0;
    public bool IsBusy => _busyOps > 0 || Transfers.Count > 0;

    private void RaiseAll() { foreach (var n in new[] { nameof(HasDrive), nameof(IsTrash), nameof(IsSearch), nameof(IsSteam), nameof(IsFiles), nameof(IsFolderView), nameof(IsEditing), nameof(CanEditHere), nameof(CanGoBack), nameof(CanGoForward), nameof(CanGoUp), nameof(EditTip), nameof(IsEmpty), nameof(EmptyTitle), nameof(EmptyText) }) Raise(n); }

    // ---- messages ----

    public void Say(string text, string? action = null, Func<Task>? run = null) { Snack = text; SnackLabel = action; _snackAction = run; _snackTimer.Stop(); _snackTimer.Start(); }
    public async Task RunSnackAction() { var a = _snackAction; Snack = null; if (a != null) await Guard(a); }

    /// <summary>Runs a command and turns failures into a readable message.</summary>
    public async Task Guard(Func<Task> work)
    {
        _busyOps++;
        try { await work(); }
        catch (OperationCanceledException) { Say("Stopped."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { Dialog.Tell(_window, "That didn't work", e is ObjectDisposedException ? "The drive was closed." : e.Message); RaiseAll(); }
        finally { _busyOps--; }
    }
    private async Task<T> Run<T>(string title, Func<Transfer, T> work)
    {
        var t = new Transfer(title); var show = Task.Delay(250); var job = Task.Run(() => work(t));
        if (await Task.WhenAny(job, show) != job) Transfers.Add(t); // quick jobs don't flash a progress bar
        KeepAwake(true);
        try { return await job; } finally { Transfers.Remove(t); _drive?.RefreshSpace(); if (Transfers.Count == 0) KeepAwake(false); }
    }

    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    private static void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000001 : 0x80000000); // long copies shouldn't be cut off by sleep; the screen may still turn off

    // ---- drives ----

    public async Task Scan()
    {
        var found = await Task.Run(DiskScanner.Find);
        foreach (var gone in Drives.Where(d => d.Partition != null && !found.Any(p => p.Key == d.Partition.Key)).ToList())
        {
            bool wasOpen = gone.IsOpen, wasEditing = gone.Volume?.IsEditable == true; await Close(gone); Drives.Remove(gone);
            if (wasOpen) Say(wasEditing ? $"“{gone.Name}” was unplugged. Next time, use Eject first." : $"“{gone.Name}” was disconnected.");
        }
        foreach (var p in found.Where(p => (p.IsRemovable || Environment.GetEnvironmentVariable("HFSREADER_TEST_ALL_DISKS") == "1") && !Drives.Any(d => d.Partition?.Key == p.Key)))
            Drives.Add(new() { Partition = p, Name = p.DiskName, Detail = p.Format == MacFormat.Hfs ? $"{Format.Bytes(p.Length)} · Not open" : p.Format == MacFormat.Apfs ? "APFS · Not supported" : "Encrypted · Not supported" });
        Raise(nameof(HasAnyDrive));
    }
    public bool HasAnyDrive => Drives.Any(d => d.Partition != null);

    public Task OpenImage(string path) => Guard(async () =>
    {
        path = Path.GetFullPath(path); var d = Drives.FirstOrDefault(x => string.Equals(x.ImagePath, path, StringComparison.OrdinalIgnoreCase));
        if (d == null) { d = new() { ImagePath = path, Name = Path.GetFileName(path), Detail = "Disk image" }; Drives.Add(d); }
        try { await OpenDrive(d); } catch { if (d.Volume == null) Drives.Remove(d); throw; }
    });

    public Task Open(DriveItem d) => Guard(() => OpenDrive(d));
    private async Task OpenDrive(DriveItem d)
    {
        if (d.Volume == null)
        {
            if (d.Partition is { Format: not MacFormat.Hfs } p) throw new HfsException(p.Format == MacFormat.Apfs ? "This drive uses APFS, the newer Mac format. This app opens Mac OS Extended (HFS+) drives only." : "This drive is encrypted or part of a CoreStorage set, which this app can't open.");
            string before = d.Detail; d.Detail = "Opening…";
            try { d.Volume = await Task.Run(() => HfsVolume.Open(d.Partition != null ? _helper.Open(d.Partition) : Images.Open(d.ImagePath!))); }
            catch { d.Detail = before; throw; }
            d.Name = d.Volume.Name; d.IsOpen = true; d.RefreshSpace();
            if (d.Volume.RecoveredJournal) Say("This drive wasn't ejected last time. Its latest changes were recovered.");
        }
        if (Drive == d && IsFolderView) return;
        _back.Clear(); _forward.Clear(); Drive = d; await Go(new(Place.Folder, 2, ""), false);
    }

    private async Task Close(DriveItem d)
    {
        var v = d.Volume; if (v == null) return;
        DragOut.ClearClipboard(v); _opened.Forget(v);
        if (_changed.Any(f => f.Volume == v)) { var keep = _changed.Where(f => f.Volume != v).ToList(); _changed.Clear(); keep.ForEach(_changed.Enqueue); Raise(nameof(PendingSave)); Raise(nameof(HasPendingSave)); }
        d.Volume = null; d.IsOpen = false; if (Drive == d) { Thumbnails.CancelPending(); _loading.Cancel(); Items = []; Games = []; Crumbs = []; Status = ""; Drive = null; }
        await Task.Run(v.Dispose);
    }

    public Task Eject(DriveItem d) => Guard(async () =>
    {
        if (d.Volume == null) return;
        if (Transfers.Count > 0) throw new HfsException("Files are still being copied. Wait for that to finish, or stop it, then eject.");
        if (_opened.HasUnsaved(d.Volume) && !Dialog.Confirm(_window, "Eject without saving changes?", "A file you opened from this drive was changed, but the change hasn't been saved back to the drive.", "Eject anyway", true)) return;
        string name = d.Name; var vol = d.Volume;
        await Task.Run(vol.CloseEditing); // surfaces any failure to finish writing before we say it is safe
        await Close(d);
        if (d.ImagePath != null) { Drives.Remove(d); return; }
        try { int disk = d.Partition!.Disk; await Task.Run(() => _helper.Eject(disk)); Drives.Remove(d); Raise(nameof(HasAnyDrive)); Say($"It's safe to unplug “{name}”."); }
        catch { d.Detail = $"{Format.Bytes(d.Partition!.Length)} · Not open"; throw; }
    });

    public Task ToggleEditing() => Guard(async () =>
    {
        try
        {
            var v = Vol;
            if (v.IsEditable) { if (Transfers.Count > 0) throw new HfsException("Files are still being copied to or from the drive."); await Task.Run(v.CloseEditing); Say("Editing is off. The drive is protected."); return; }
            await TurnOnEditing(v);
        }
        finally { RaiseAll(); }
    });
    /// <summary>Asks to turn on editing if it is off. Returns false if the user declined.</summary>
    private async Task<bool> TurnOnEditing(HfsVolume v)
    {
        try
        {
            if (v.IsEditable) return true;
            if (v.EditBlocker != null) throw new HfsException(v.EditBlocker);
            if (!Dialog.Confirm(_window, "Turn on editing?", $"You'll be able to add, change and delete files on “{v.Name}”. The drive is checked first, which can take a minute.\n\nKeep a second copy of anything you can't replace, and always eject before unplugging.", "Turn on editing")) return false;
            await Run("Checking the drive", t => { v.EnableEditing(new Fraction(p => t.ReportSimple("Making sure everything is in order…", p)), t.Token); return 0; });
            Say("Editing is on."); return true;
        }
        finally { RaiseAll(); }
    }
    private sealed class Fraction(Action<double> a) : IProgress<double> { public void Report(double v) => a(v); }

    // ---- moving around ----

    private async Task Go(Location to, bool remember = true)
    {
        var v = Vol; if (remember && to != _at) { _back.Push(_at); _forward.Clear(); }
        _loading.Cancel(); _loading = new(); var ct = _loading.Token; Thumbnails.CancelPending(); _at = to; IsLoading = true; Items = []; RaiseAll();
        try
        {
            if (to.Place == Place.Search)
            {
                Crumbs = [new("Search results", 0, true)]; Status = "Searching…"; var found = new List<EntryItem>();
                await Task.Run(() =>
                {
                    var paths = new Dictionary<uint, string>();
                    foreach (var e in v.Search(to.Query, ct))
                    {
                        if (!paths.TryGetValue(e.ParentId, out var p)) paths[e.ParentId] = p = string.Join(" › ", v.PathTo(e.ParentId).Select(x => x.Name));
                        found.Add(new(e, v, null, p)); if (found.Count >= 5000) break;
                    }
                }, ct);
                if (ct.IsCancellationRequested) return; Items = Sorted(found);
            }
            else if (to.Place == Place.Steam)
            {
                Crumbs = [new("Steam games", 0, true)]; var l = await Task.Run(() => FindGames(v), ct); if (ct.IsCancellationRequested) return;
                Games = l; IsLoading = false; RaiseAll(); Status = l.Count == 0 ? "" : l.Count == 1 ? "1 game" : $"{l.Count:N0} games"; return;
            }
            else if (to.Place == Place.Trash) { Crumbs = [new("Trash", 0, true)]; var l = await Task.Run(() => v.ListTrash().Select(t => new EntryItem(t.Item, v, t)).ToList(), ct); if (!ct.IsCancellationRequested) Items = Sorted(l); }
            else
            {
                var (list, path) = await Task.Run(() => (v.List(to.Folder).Where(e => ShowHidden || !e.IsHidden).Select(e => new EntryItem(e, v)).ToList(), v.PathTo(to.Folder)), ct);
                if (ct.IsCancellationRequested) return;
                Crumbs = path.Select((p, i) => new Crumb(i == 0 ? v.Name : p.Name, p.ContentId, i == path.Count - 1)).ToList(); Items = Sorted(list);
            }
            UpdateStatus([]);
        }
        catch (OperationCanceledException) { }
        finally { if (!ct.IsCancellationRequested) { IsLoading = false; RaiseAll(); } }
    }
    public Task Enter(uint folder) => Guard(() => Go(new(Place.Folder, folder, "")));
    public Task ShowTrash() => Guard(() => Go(new(Place.Trash, 2, "")));
    public Task Search(string q) => Guard(async () => { if (!HasDrive) return; if (q.Trim().Length > 0) await Go(new(Place.Search, _at.Folder, q.Trim()), !IsSearch); else if (IsSearch) await Go(new(Place.Folder, _at.Folder, "")); });
    public Task Refresh() => HasDrive ? Guard(() => Go(_at, false)) : Scan();
    public Task Back() => Guard(async () => { if (CanGoBack) { _forward.Push(_at); await Go(_back.Pop(), false); } });
    public Task Forward() => Guard(async () => { if (CanGoForward) { _back.Push(_at); await Go(_forward.Pop(), false); } });
    public Task Up() => Guard(async () => { if (!CanGoUp) return; uint to = _at.Folder; if (IsFolderView) to = (await Task.Run(() => Vol.Get(_at.Folder)))?.ParentId ?? 2; await Go(new(Place.Folder, Math.Max(2, to), "")); });

    // ---- sorting ----

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int StrCmpLogicalW(string a, string b);
    private SortBy _sort = SortBy.Name; private bool _descending; private bool _hidden;
    public bool ShowHidden { get => _hidden; set { if (Set(ref _hidden, value) && HasDrive) _ = Refresh(); } }
    public string SortMark(SortBy s) => s == _sort ? _descending ? " ↓" : " ↑" : "";
    public string NameHead => "Name" + SortMark(SortBy.Name); public string DateHead => (IsTrash ? "Deleted" : "Modified") + SortMark(SortBy.Modified); public string SizeHead => "Size" + SortMark(SortBy.Size); public string KindHead => "Kind" + SortMark(SortBy.Kind);
    public void Sort(SortBy s) { if (s == _sort) _descending = !_descending; else { _sort = s; _descending = s is SortBy.Modified or SortBy.Size; } Items = Sorted(Items); }
    private List<EntryItem> Sorted(List<EntryItem> l)
    {
        foreach (var n in new[] { nameof(NameHead), nameof(DateHead), nameof(SizeHead), nameof(KindHead) }) Raise(n);
        int Dir(int c) => _descending ? -c : c;
        var r = new List<EntryItem>(l);
        r.Sort((a, b) =>
        {
            if (a.IsFolder != b.IsFolder) return a.IsFolder ? -1 : 1;
            int c = _sort switch { SortBy.Modified => Dir(Nullable.Compare(a.Trashed?.DeletedUtc ?? a.Entry.Modified, b.Trashed?.DeletedUtc ?? b.Entry.Modified)), SortBy.Size => Dir(a.IsFolder ? a.Entry.ItemCount.CompareTo(b.Entry.ItemCount) : a.Entry.Size.CompareTo(b.Entry.Size)), SortBy.Kind => Dir(string.Compare(a.Kind, b.Kind, StringComparison.CurrentCultureIgnoreCase)), _ => 0 };
            if (c == 0) { c = StrCmpLogicalW(a.Name, b.Name); if (_sort == SortBy.Name) c = Dir(c); }
            return c != 0 ? c : a.Entry.Id.CompareTo(b.Entry.Id);
        });
        return r;
    }

    public void UpdateStatus(IReadOnlyList<EntryItem> sel)
    {
        if (!HasDrive) { Status = ""; return; }
        if (IsSteam) return;
        long size = sel.Where(s => !s.IsFolder).Sum(s => s.Entry.Size);
        Status = sel.Count > 0 ? $"{sel.Count:N0} selected" + (size > 0 ? $" · {Format.Bytes(size)}" : "") : Items.Count >= 5000 && IsSearch ? "First 5,000 matches" : Format.Items(Items.Count);
    }

    // ---- file commands ----

    private AskConflict Asker()
    {
        Conflict? all = null;
        return (name, toDrive) => { if (all is { } a) return a; var (c, every) = _window.Dispatcher.Invoke(() => Dialog.AskConflict(_window, name, toDrive)); if (every) all = c; return c; };
    }
    private void Summarise(CopyResult r, string done)
    {
        if (r.Problems.Count > 0) Dialog.Tell(_window, $"{r.Problems.Count:N0} {(r.Problems.Count == 1 ? "file" : "files")} couldn't be copied", string.Join("\n", r.Problems.Take(8)) + (r.Problems.Count > 8 ? $"\n…and {r.Problems.Count - 8:N0} more" : ""));
        else Say($"{r.Copied:N0} {(r.Copied == 1 ? "file" : "files")} {done}" + (r.Skipped > 0 ? $", {r.Skipped:N0} skipped." : "."));
    }
    private static string Count(IReadOnlyList<EntryItem> l) => l.Count == 1 ? $"“{l[0].Name}”" : $"{l.Count:N0} items";

    public Task CopyToPc(IReadOnlyList<EntryItem> sel, string? folder = null) => Guard(async () =>
    {
        if (sel.Count == 0) return;
        if (folder == null) { var d = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where to copy the files" }; if (d.ShowDialog(_window) != true) return; folder = d.FolderName; }
        var v = Vol; Summarise(await Run($"Copying {Count(sel)} to your PC", t => Copier.ToPc(v, sel.Select(s => s.Entry), folder, t, Asker())), "copied to your PC");
    });
    public Task AddFiles(IReadOnlyList<string> paths, uint? into = null) => Guard(async () =>
    {
        if (paths.Count == 0 || !IsFolderView) return; var v = Vol; uint f = into ?? _at.Folder; if (!await TurnOnEditing(v)) return;
        try { Summarise(await Run($"Adding {(paths.Count == 1 ? $"“{Path.GetFileName(paths[0].TrimEnd('\\'))}”" : $"{paths.Count:N0} items")} to the drive", t => Copier.ToDrive(v, f, paths, t, Asker())), "added to the drive"); }
        finally { await Reload(); }
    });

    // ---- Steam ----

    private List<GameItem> _games = []; private bool _steamBusy;
    public List<GameItem> Games { get => _games; private set { Set(ref _games, value); Raise(nameof(NoGames)); Raise(nameof(CanBackUpAll)); } }
    public bool NoGames => IsSteam && !IsLoading && Games.Count == 0;
    public bool CanUseSteam => !_steamBusy; public bool CanBackUpAll => !_steamBusy && Games.Count(g => g.NeedsBackup) > 1;
    private void SetSteamBusy(bool on) { _steamBusy = on; Raise(nameof(CanUseSteam)); Raise(nameof(CanBackUpAll)); }
    public Task ShowSteam() => Guard(() => Go(new(Place.Steam, 2, "")));

    private static List<GameItem> FindGames(HfsVolume v)
    {
        string? root = Steam.FindRoot(); var pc = root == null ? [] : Steam.Installed(Steam.Libraries(root)); var drive = Steam.Backups(v);
        var copies = Steam.FindCopies(v, pc.Where(g => !drive.Any(b => b.Info.AppId == g.Info.AppId)).ToList());
        string? Where(string id) => copies.TryGetValue(id, out var c) ? c.ParentId == 2 ? v.Name : v.Get(c.ParentId)?.Name : null;
        return pc.Select(g => g.Info.AppId).Concat(drive.Select(b => b.Info.AppId)).Distinct().Select(id => new GameItem(pc.FirstOrDefault(g => g.Info.AppId == id), drive.FirstOrDefault(b => b.Info.AppId == id), Steam.Artwork(root, id) is { } art ? Thumbnails.FromFile(art, 200) : null, copies.GetValueOrDefault(id), Where(id))).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public Task BackUpGames(IReadOnlyList<GameItem> games) => Guard(async () =>
    {
        if (_steamBusy || games.Count == 0) return; var v = Vol; SetSteamBusy(true);
        try
        {
            if (!await TurnOnEditing(v)) return;
            foreach (var g in games) await Run($"Backing up “{g.Name}”", t => { if (g.CanAdopt) Steam.Adopt(v, g.Pc!, g.Copy!, t); else Steam.Backup(v, g.Pc!, t); return 0; });
            Say(games.Count == 1 ? $"“{games[0].Name}” is backed up." : $"{games.Count} games are backed up.");
        }
        finally { SetSteamBusy(false); if (IsSteam && _drive?.Volume == v) await Reload(); }
    });
    public Task RestoreGame(GameItem g) => Guard(async () =>
    {
        if (_steamBusy) return; var v = Vol; SetSteamBusy(true);
        try { await Run($"Restoring “{g.Name}”", t => Steam.Restore(v, g.Backup!, Steam.FindRoot() is { } r ? Steam.Libraries(r) : [], t)); Say($"“{g.Name}” is restored. Restart Steam to see it."); }
        finally { SetSteamBusy(false); if (IsSteam && _drive?.Volume == v) await Reload(); }
    });

    private void RequireEditing() { if (!IsEditing) throw new HfsException(_drive?.Volume?.EditBlocker ?? "Turn on editing first, using the switch at the top right."); }
    private async Task Reload() { if (HasDrive) await Go(_at, false); }

    public async Task PickAndAdd() { if (!CanEditHere) return; var d = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Choose files to add to the drive" }; if (d.ShowDialog(_window) == true) await AddFiles(d.FileNames); }
    public Task NewFolder() => Guard(async () =>
    {
        RequireEditing(); if (!CanEditHere) return; var v = Vol; uint f = _at.Folder;
        if (Dialog.Ask(_window, "New folder", "Folder name", v.UnusedName(f, "New folder"), "Create", s => Check(v, f, s, 0)) is { } name) { await Run("Creating folder", _ => v.CreateFolder(f, name)); await Reload(); }
    });
    private static string? Check(HfsVolume v, uint folder, string name, uint self) => HfsText.ValidateNewName(name.Trim()) ?? (v.Lookup(folder, name.Trim()) is { } e && e.Id != self ? "An item with that name already exists here." : null);
    public Task Rename(EntryItem i) => Guard(async () =>
    {
        RequireEditing(); if (i.Trashed != null) return; var v = Vol;
        if (Dialog.Ask(_window, "Rename", "New name", i.Name, "Rename", s => Check(v, i.Entry.ParentId, s, i.Entry.Id), !i.IsFolder) is { } n && n != i.Name) { await Run("Renaming", _ => v.Rename(i.Entry.Id, n)); await Reload(); }
    });
    public Task MoveInto(IReadOnlyList<HfsEntry> l, uint folder) => Guard(async () =>
    {
        RequireEditing(); var v = Vol; var move = l.Where(e => e.ParentId != folder && e.Id != folder).ToList(); if (move.Count == 0) return;
        try { await Run("Moving", _ => { foreach (var e in move) v.Move(e.Id, folder); return 0; }); Say($"{(move.Count == 1 ? $"“{move[0].Name}”" : $"{move.Count:N0} items")} moved."); } finally { await Reload(); }
    });
    public Task Delete(IReadOnlyList<EntryItem> sel) => Guard(async () =>
    {
        if (sel.Count == 0) return; RequireEditing(); var v = Vol;
        if (IsTrash)
        {
            if (!Dialog.Confirm(_window, $"Permanently delete {Count(sel)}?", "This can't be undone.", "Delete permanently", true)) return;
            try { await Run("Deleting", t => { foreach (var s in sel) v.DeleteFromTrash(s.Trashed!, t.Token); return 0; }); Say("Deleted permanently."); } finally { await Reload(); }
            return;
        }
        var ids = sel.Select(s => s.Entry.Id).ToHashSet();
        try { await Run("Moving to trash", _ => { foreach (var s in sel) v.MoveToTrash(s.Entry.Id); return 0; }); } finally { await Reload(); }
        Say($"{Count(sel)} moved to the drive's trash.", "Undo", async () => { await Run("Restoring", _ => { foreach (var t in v.ListTrash().Where(t => ids.Contains(t.Item.Id))) v.Restore(t); return 0; }); await Reload(); });
    });
    public Task Restore(IReadOnlyList<EntryItem> sel) => Guard(async () =>
    {
        if (sel.Count == 0) return; RequireEditing(); var v = Vol;
        try { await Run("Restoring", _ => { foreach (var s in sel) v.Restore(s.Trashed!); return 0; }); Say($"{Count(sel)} restored."); } finally { await Reload(); }
    });

    public Task OpenItem(EntryItem i) => Guard(async () =>
    {
        if (i.Trashed != null) { Say("Restore the item to open it."); return; }
        if (i.IsFolder) { await Go(new(Place.Folder, i.Entry.ContentId, "")); return; }
        if (i.Entry.Kind == EntryKind.Symlink) throw new HfsException("This is a Mac link to another location, so it can't be opened here.");
        var t = new Transfer($"Opening “{i.Name}”"); Transfers.Add(t); try { await _opened.Open(i, t); } finally { Transfers.Remove(t); }
    });

    public Task SavePending() => Guard(async () =>
    {
        if (!_changed.TryPeek(out var f)) return;
        if (!f.Volume.IsEditable) { await ToggleEditing(); if (!f.Volume.IsEditable) return; }
        await Run($"Updating “{f.Name}”", t => { _opened.Update(f, t); return 0; });
        NextPending(); Say($"“{f.Name}” was updated on the drive."); await Reload();
    });
    public void DismissPending() { if (_changed.TryPeek(out var f)) _opened.Dismiss(f); NextPending(); }
    private void NextPending() { _changed.TryDequeue(out _); Raise(nameof(PendingSave)); Raise(nameof(HasPendingSave)); }

    /// <summary>Asks about unfinished work, then closes everything. Returns false if the user wants to stay.</summary>
    public async Task<bool> Shutdown()
    {
        if (Transfers.Count > 0) { if (!Dialog.Confirm(_window, "Stop copying and close?", "Files that haven't finished copying will be left out.", "Stop and close", true)) return false; foreach (var t in Transfers.ToList()) t.Cancel(); for (int i = 0; i < 100 && Transfers.Count > 0; i++) await Task.Delay(100); }
        if (_opened.HasUnsaved() && !Dialog.Confirm(_window, "Close without saving changes?", "A file you opened from the drive was changed, but the change hasn't been saved back.", "Close anyway", true)) return false;
        try { foreach (var d in Drives.Where(d => d.Volume != null).ToList()) { await Task.Run(d.Volume!.CloseEditing); await Close(d); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Dialog.Tell(_window, "The drive didn't close cleanly", e.Message + " Its journal keeps the files consistent."); }
        _helper.Dispose(); _opened.Dispose(); return true;
    }
}
