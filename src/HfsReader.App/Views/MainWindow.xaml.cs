using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Hfs.Core;
using HfsReader.Models;
using HfsReader.Services;

namespace HfsReader.Views;

public partial class MainWindow : Window
{
    private readonly Shell _shell; private readonly DispatcherTimer _rescan, _type; private Point _down; private EntryItem? _downOn; private bool _collapseOnUp, _closing; private int _preview; private bool _settingSearch;

    public MainWindow(string? image)
    {
        InitializeComponent(); DataContext = _shell = new Shell(this);
        _rescan = new() { Interval = TimeSpan.FromMilliseconds(700) }; _rescan.Tick += async (_, _) => { _rescan.Stop(); await _shell.Scan(); UpdateWelcome(); };
        _type = new() { Interval = TimeSpan.FromMilliseconds(350) }; _type.Tick += async (_, _) => { _type.Stop(); await _shell.Search(SearchBox.Text); };
        _shell.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(Shell.Items) or nameof(Shell.IsList)) SelectionUpdated(); if (e.PropertyName == nameof(Shell.IsSearch) && !_shell.IsSearch && SearchBox.Text.Length > 0 && !_type.IsEnabled) { _settingSearch = true; SearchBox.Text = ""; _settingSearch = false; } };
        Loaded += async (_, _) => { UpdateWelcome(); if (image != null) await _shell.OpenImage(image); await _shell.Scan(); UpdateWelcome(); };
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!.AddHook((IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled) => { if (m == 0x219) { _rescan.Stop(); _rescan.Start(); } return IntPtr.Zero; }); // hardware changed
        var area = SystemParameters.WorkArea; Width = Math.Max(MinWidth, Math.Min(Width, area.Width * 0.92)); Height = Math.Max(MinHeight, Math.Min(Height, area.Height * 0.92)); // small or zoomed screens
        StateChanged += (_, _) => Root.Margin = WindowState == WindowState.Maximized ? new(7) : new(0);
        ThemeText.Text = App.IsNight ? "Light theme" : "Dark theme";
        Closing += async (_, e) => { if (_closing) return; e.Cancel = true; if (await _shell.Shutdown()) { _closing = true; _ = Dispatcher.BeginInvoke(Close); } };
    }

    private ListBox Active => _shell.IsList ? ListView : GridView;
    private List<EntryItem> Selected => Active.SelectedItems.Cast<EntryItem>().ToList();

    // ---- welcome ----
    private void UpdateWelcome()
    {
        NoDrives.Visibility = _shell.Drives.Count == 0 ? Visibility.Visible : Visibility.Collapsed; var d = _shell.Drives.FirstOrDefault(x => x.Partition is { Format: Helper.MacFormat.Hfs });
        WelcomeTitle.Text = d == null ? "Connect a Mac drive" : "Your Mac drive is ready"; WelcomeButton.Content = d == null ? "Open a disk image" : "Open drive"; WelcomeButton.Tag = d;
        WelcomeText.Text = d == null ? "Plug in a drive formatted as Mac OS Extended (HFS+) and it will appear here." : "It opens protected, so nothing on it can change. Windows will ask for permission to read the drive directly.";
    }
    private async void Welcome_Click(object s, RoutedEventArgs e) { if (WelcomeButton.Tag is DriveItem d) await _shell.Open(d); else PickImage(); }
    private async void PickImage() { var d = new Microsoft.Win32.OpenFileDialog { Title = "Open a disk image", Filter = "Disk images|*.img;*.dmg;*.iso;*.raw;*.dd;*.hfs|All files|*.*" }; if (d.ShowDialog(this) == true) { await _shell.OpenImage(d.FileName); UpdateWelcome(); } }

    // ---- window and sidebar ----
    private void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object s, RoutedEventArgs e) => Close();
    private void OpenImage_Click(object s, RoutedEventArgs e) => PickImage();
    private void Hidden_Click(object s, RoutedEventArgs e) { _shell.ShowHidden = !_shell.ShowHidden; HiddenText.Text = _shell.ShowHidden ? "Hide hidden items" : "Show hidden items"; }
    private void Theme_Click(object s, RoutedEventArgs e) { App.SetTheme(!App.IsNight); ThemeText.Text = App.IsNight ? "Light theme" : "Dark theme"; ListView.Items.Refresh(); GridView.Items.Refresh(); GamesList.Items.Refresh(); SelectionUpdated(); }
    private async void Drive_Click(object s, RoutedEventArgs e) => await _shell.Open((DriveItem)((FrameworkElement)s).DataContext);
    private async void Eject_Click(object s, RoutedEventArgs e) { await _shell.Eject((DriveItem)((FrameworkElement)s).DataContext); UpdateWelcome(); }
    private async void Trash_Click(object s, RoutedEventArgs e) => await _shell.ShowTrash();

    private async void Steam_Click(object s, RoutedEventArgs e) => await _shell.ShowSteam();
    private static GameItem Game(object s) => (GameItem)((FrameworkElement)s).DataContext;
    private async void BackUp_Click(object s, RoutedEventArgs e) => await _shell.BackUpGames([Game(s)]);
    private async void BackUpAll_Click(object s, RoutedEventArgs e) => await _shell.BackUpGames(_shell.Games.Where(g => g.NeedsBackup).ToList());
    private async void RestoreGame_Click(object s, RoutedEventArgs e) => await _shell.RestoreGame(Game(s));

    // ---- commands ----
    private async void Back_Click(object s, RoutedEventArgs e) => await _shell.Back();
    private async void Forward_Click(object s, RoutedEventArgs e) => await _shell.Forward();
    private async void Up_Click(object s, RoutedEventArgs e) => await _shell.Up();
    private async void Crumb_Click(object s, RoutedEventArgs e) { if (((FrameworkElement)s).DataContext is Crumb { Id: > 0 } c) await _shell.Enter(c.Id); }
    // Responds to the switch however it is operated: mouse, keyboard or an accessibility tool.
    private async void Edit_Toggled(object s, RoutedEventArgs e)
    {
        if (EditSwitch.IsChecked == _shell.IsEditing || !EditSwitch.IsEnabled) return;
        EditSwitch.IsEnabled = false;
        try { await Dispatcher.Yield(); await _shell.ToggleEditing(); } finally { EditSwitch.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, _shell.IsEditing); EditSwitch.IsEnabled = true; }
    }
    private async void CopyToPc_Click(object s, RoutedEventArgs e) => await _shell.CopyToPc(Selected);
    private async void Add_Click(object s, RoutedEventArgs e) => await _shell.PickAndAdd();
    private async void NewFolder_Click(object s, RoutedEventArgs e) => await _shell.NewFolder();
    private async void Rename_Click(object s, RoutedEventArgs e) { if (Selected is [var one]) await _shell.Rename(one); }
    private async void Delete_Click(object s, RoutedEventArgs e) => await _shell.Delete(Selected);
    private async void Restore_Click(object s, RoutedEventArgs e) => await _shell.Restore(Selected);
    private async void Open_Click(object s, RoutedEventArgs e) { if (Selected is [var one]) await _shell.OpenItem(one); }
    private async void Save_Click(object s, RoutedEventArgs e) => await _shell.SavePending();
    private void Dismiss_Click(object s, RoutedEventArgs e) => _shell.DismissPending();
    private async void Snack_Click(object s, RoutedEventArgs e) => await _shell.RunSnackAction();
    private void Cancel_Click(object s, RoutedEventArgs e) => ((Transfer)((FrameworkElement)s).DataContext).Cancel();
    private void Sort_Click(object s, RoutedEventArgs e) => _shell.Sort(Enum.Parse<SortBy>((string)((FrameworkElement)s).Tag));
    private void Search_Changed(object s, TextChangedEventArgs e) { if (_settingSearch) return; _type.Stop(); _type.Start(); }
    private async void Search_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Escape) { SearchBox.Text = ""; Active.Focus(); } else if (e.Key == Key.Enter) { _type.Stop(); await _shell.Search(SearchBox.Text); } }
    private void Menu_Opened(object s, RoutedEventArgs e)
    {
        var m = ((ContextMenu)s).Items.Cast<MenuItem>().ToList(); var sel = Selected; bool trash = _shell.IsTrash, edit = _shell.IsEditing;
        m[0].IsEnabled = sel.Count == 1 && !trash; m[1].IsEnabled = sel.Count > 0; m[2].IsEnabled = sel.Count == 1 && edit && !trash; m[3].Visibility = trash ? Visibility.Visible : Visibility.Collapsed; m[3].IsEnabled = edit && sel.Count > 0; m[4].IsEnabled = edit && sel.Count > 0; m[4].Header = trash ? "Delete permanently" : "Delete";
    }

    protected override async void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e); if (e.OriginalSource is TextBox || !_shell.HasDrive) return;
        var mod = Keyboard.Modifiers; var key = e.Key == Key.System ? e.SystemKey : e.Key; Func<Task>? run = (key, mod) switch
        {
            (Key.Left, ModifierKeys.Alt) or (Key.Back, ModifierKeys.None) or (Key.BrowserBack, _) => _shell.Back, (Key.Right, ModifierKeys.Alt) or (Key.BrowserForward, _) => _shell.Forward, (Key.Up, ModifierKeys.Alt) => _shell.Up, (Key.F5, _) => _shell.Refresh,
            (Key.Enter, ModifierKeys.None) when e.OriginalSource is ListBoxItem && Selected is [var o] => () => _shell.OpenItem(o), (Key.F2, _) when Selected is [var r] => () => _shell.Rename(r), (Key.Delete, _) when Selected is { Count: > 0 } d => () => _shell.Delete(d),
            (Key.S, ModifierKeys.Control) when Selected is { Count: > 0 } c => () => _shell.CopyToPc(c), (Key.N, ModifierKeys.Control | ModifierKeys.Shift) => _shell.NewFolder, (Key.V, ModifierKeys.Control) => Paste,
            (Key.C, ModifierKeys.Control) when Selected is { Count: > 0 } c => () => { new DragOut(c[0].Volume, c.Select(x => x.Entry).ToList()).Copy(); _shell.Say($"{(c.Count == 1 ? $"“{c[0].Name}”" : $"{c.Count:N0} items")} copied. Paste in Explorer."); return Task.CompletedTask; },
            (Key.F, ModifierKeys.Control) => () => { SearchBox.Focus(); return Task.CompletedTask; }, _ => null,
        };
        if (run == null) return; e.Handled = true; await run();
    }
    protected override async void OnMouseUp(MouseButtonEventArgs e) { base.OnMouseUp(e); if (e.ChangedButton == MouseButton.XButton1) await _shell.Back(); else if (e.ChangedButton == MouseButton.XButton2) await _shell.Forward(); }
    private async Task Paste() { if (_shell.IsFolderView && Clipboard.ContainsFileDropList()) await _shell.AddFiles(Clipboard.GetFileDropList().Cast<string>().ToList()); }

    // ---- selection and details ----
    private void Selection_Changed(object s, SelectionChangedEventArgs e) { if (s == Active) SelectionUpdated(); }
    private async void SelectionUpdated()
    {
        var sel = Selected; _shell.UpdateStatus(sel); CopyButton.IsEnabled = sel.Count > 0; RenameButton.IsEnabled = sel.Count == 1 && !_shell.IsTrash; DeleteButton.IsEnabled = RestoreButton.IsEnabled = sel.Count > 0; RestoreButton.IsEnabled &= _shell.IsEditing;
        int ticket = ++_preview; if (sel is not [var i]) { Details.Visibility = Visibility.Collapsed; return; }
        Details.Visibility = Visibility.Visible; DImage.Source = null; DText.Text = ""; DIconBox.Visibility = Visibility.Visible; DIcon.Data = (Geometry)FindResource(i.IconKey); DIcon.Stroke = (Brush)FindResource(i.IconBrushKey);
        DName.Text = i.Name; DKind.Text = i.Kind; DSize.Text = i.IsFolder ? Models.Format.Items(i.Entry.ItemCount) : $"{Models.Format.Bytes(i.Entry.Size)}"; DModified.Text = Models.Format.When(i.Entry.Modified); DCreated.Text = Models.Format.When(i.Entry.Created);
        DNote.Text = i.IsLocked ? "Locked on the Mac, so it's read-only here." : i.Entry.IsHardLink ? "Shared with other folders on the drive, so it's read-only here." : ""; DOpen.IsEnabled = !_shell.IsTrash;
        if (i.IsFolder) return;
        try
        {
            await Task.Delay(120); if (ticket != _preview) return; // skip previews while arrowing quickly
            ImageSource? img = null; string? text = null; await Task.Run(() => { if (i.Type == FileType.Image) img = Thumbnails.Decode(i, 640, false); else text = Thumbnails.TextPreview(i); });
            if (ticket != _preview) return; DImage.Source = img; DText.Text = text ?? ""; if (img != null || !string.IsNullOrEmpty(text)) DIconBox.Visibility = Visibility.Collapsed;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }
    private static EntryItem? Under(object source) { for (var d = source as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d)) if (d is ListBoxItem { DataContext: EntryItem i }) return i; return null; }
    private async void Item_DoubleClick(object s, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Left && Under(e.OriginalSource) is { } i) await _shell.OpenItem(i); }

    // ---- dragging out ----
    private void Item_Down(object s, MouseButtonEventArgs e)
    {
        _down = e.GetPosition(this); _downOn = Under(e.OriginalSource); _collapseOnUp = false;
        if (_downOn == null) { if (e.OriginalSource is not System.Windows.Controls.Primitives.Thumb and not System.Windows.Shapes.Rectangle && Keyboard.Modifiers == ModifierKeys.None && e.GetPosition(Active).X < Active.ActualWidth - 14) Active.UnselectAll(); return; }
        // Pressing on one of several selected items must not drop the others until we know it isn't a drag.
        if (Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1 && Active.SelectedItems.Count > 1 && Active.SelectedItems.Contains(_downOn)) { _collapseOnUp = true; e.Handled = true; }
    }
    private void Item_Up(object s, MouseButtonEventArgs e) { if (_collapseOnUp && _downOn != null) Active.SelectedItem = _downOn; if (_collapseOnUp && Active.SelectedItems.Count > 1) { Active.UnselectAll(); Active.SelectedItem = _downOn; } _collapseOnUp = false; _downOn = null; }
    private void Item_Move(object s, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _downOn == null || _shell.IsTrash) return; var d = e.GetPosition(this) - _down;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _collapseOnUp = false; var sel = Selected; if (!sel.Contains(_downOn)) return; _downOn = null;
        new DragOut(sel[0].Volume, sel.Select(x => x.Entry).ToList()).Drag(_shell.IsEditing);
    }

    // ---- dropping in ----
    protected override void OnDragOver(DragEventArgs e)
    {
        e.Handled = true; bool ours = DragOut.Current != null, files = e.Data.GetDataPresent(DataFormats.FileDrop); var over = Under(e.OriginalSource);
        e.Effects = !_shell.IsFolderView ? DragDropEffects.None : ours ? _shell.IsEditing && over is { IsFolder: true } && !DragOut.Current!.Entries.Any(x => x.Id == over.Entry.Id) ? DragDropEffects.Move : DragDropEffects.None : files ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.Visibility = e.Effects == DragDropEffects.Copy ? Visibility.Visible : Visibility.Collapsed;
    }
    protected override void OnDragLeave(DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;
    protected override void OnDrop(DragEventArgs e)
    {
        e.Handled = true; DropHint.Visibility = Visibility.Collapsed; if (!_shell.IsFolderView) return; var over = Under(e.OriginalSource); uint? into = over is { IsFolder: true } ? over.Entry.ContentId : null;
        // Start after the drop returns, so the program we came from isn't kept waiting.
        if (DragOut.Current is { } mine) { if (into is { } f) { var l = mine.Entries; Dispatcher.BeginInvoke(async () => await _shell.MoveInto(l, f)); } }
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] p) Dispatcher.BeginInvoke(async () => await _shell.AddFiles(p, into));
    }
}
