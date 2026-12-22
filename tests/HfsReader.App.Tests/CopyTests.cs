using System.IO;
using System.Runtime.InteropServices;
using Hfs.Core;
using HfsReader.Models;
using HfsReader.Services;
using ImageGen;
namespace HfsReader.App.Tests;

public sealed class CopyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hfsr-tests-").FullName; private readonly HfsVolume _v;
    public CopyTests() { var d = new MemoryDevice(new byte[48 << 20]); HfsFormatter.Format(d); _v = HfsVolume.Open(d); _v.EnableEditing(); }
    public void Dispose() { _v.Dispose(); Directory.Delete(_dir, true); }
    private static byte[] Data(int n, int s) { var b = new byte[n]; new Random(s).NextBytes(b); return b; }
    private HfsEntry Put(uint p, string n, byte[] b, DateTime? t = null) => _v.CreateFile(p, n, new MemoryStream(b), b.Length, t, t);
    private string Sub(string n) => Directory.CreateDirectory(Path.Combine(_dir, n)).FullName;

    [Fact] public void RoundTripKeepsContentNamesAndDates()
    {
        string src = Sub("src"); var when = new DateTime(2021, 3, 4, 5, 6, 8, DateTimeKind.Utc);
        Directory.CreateDirectory(Path.Combine(src, "été", "deep")); var big = Data(5_000_123, 1);
        File.WriteAllBytes(Path.Combine(src, "big.bin"), big); File.WriteAllBytes(Path.Combine(src, "empty"), []); File.WriteAllBytes(Path.Combine(src, "été", "deep", "日本.txt"), [1, 2]); File.SetLastWriteTimeUtc(Path.Combine(src, "big.bin"), when);
        var r = Copier.ToDrive(_v, 2, [src], new Transfer("t"), (_, _) => throw new Exception("no conflict expected")); Assert.Equal(3, r.Copied); Assert.Empty(r.Problems); Assert.True(_v.Check().IsHealthy);
        string dst = Sub("dst"); r = Copier.ToPc(_v, _v.List(2), dst, new Transfer("t"), (_, _) => throw new Exception()); Assert.Equal(3, r.Copied);
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(dst, "src", "big.bin"))); Assert.Equal(when, File.GetLastWriteTimeUtc(Path.Combine(dst, "src", "big.bin"))); Assert.Equal([1, 2], File.ReadAllBytes(Path.Combine(dst, "src", "été", "deep", "日本.txt"))); Assert.Empty(File.ReadAllBytes(Path.Combine(dst, "src", "empty")));
    }

    [Theory] [InlineData(Conflict.Replace)] [InlineData(Conflict.KeepBoth)] [InlineData(Conflict.Skip)]
    public void ConflictsBothWays(Conflict c)
    {
        Put(2, "a.txt", [1]); string d = Sub("d"); File.WriteAllBytes(Path.Combine(d, "a.txt"), [2]);
        Copier.ToPc(_v, _v.List(2), d, new Transfer("t"), (_, _) => c);
        Assert.Equal(c == Conflict.Replace ? [1] : new byte[] { 2 }, File.ReadAllBytes(Path.Combine(d, "a.txt"))); Assert.Equal(c == Conflict.KeepBoth, File.Exists(Path.Combine(d, "a 2.txt"))); Assert.Empty(Directory.GetFiles(d, "*.partial"));
        File.WriteAllBytes(Path.Combine(d, "a.txt"), [3]); Copier.ToDrive(_v, 2, [Path.Combine(d, "a.txt")], new Transfer("t"), (_, _) => c);
        using var s = _v.OpenRead(_v.Lookup(2, "a.txt")!); Assert.Equal(c == Conflict.Replace ? 3 : 1, s.ReadByte()); Assert.Equal(c == Conflict.KeepBoth ? 2 : 1, _v.List(2).Count); Assert.True(_v.Check().IsHealthy);
    }

    [Fact] public void MacOnlyNamesBecomeSafeAndDistinct()
    {
        Put(2, "a?b", [1]); Put(2, "a*b", [2]); Put(2, "con", [3]); string d = Sub("d");
        Assert.Equal(3, Copier.ToPc(_v, _v.List(2), d, new Transfer("t"), (_, _) => Conflict.Cancel).Copied); Assert.Equal(["_con", "a_b", "a_b 2"], Directory.GetFiles(d).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact] public void CancelLeavesNoPartialFile()
    {
        Put(2, "big", Data(20_000_000, 1)); string d = Sub("d"); var t = new Transfer("t"); t.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Copier.ToPc(_v, _v.List(2), d, t, (_, _) => Conflict.Cancel)); Assert.Empty(Directory.GetFileSystemEntries(d));
    }

    // ---- drag-out, through the same Windows drop target Explorer uses ----
    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget { void DragEnter(System.Runtime.InteropServices.ComTypes.IDataObject d, int keys, long pt, ref int effect); void DragOver(int keys, long pt, ref int effect); void DragLeave(); void Drop(System.Runtime.InteropServices.ComTypes.IDataObject d, int keys, long pt, ref int effect); }
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { [return: MarshalAs(UnmanagedType.Interface)] object BindToHandler(IntPtr ctx, in Guid handler, in Guid iid); }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)] private static extern void SHCreateItemFromParsingName(string path, IntPtr ctx, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out object item);
    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr r);

    [Fact] public void DropOnAWindowsFolder()
    {
        var f = _v.CreateFolder(2, "Album"); var inner = _v.CreateFolder(f.Id, "Raw"); var a = Data(3_000_001, 1); var b = Data(77, 2); Put(f.Id, "one.jpg", a); Put(inner.Id, "two?.jpg", b); Put(2, "zero", []); string d = Sub("drop"); Exception? err = null;
        var th = new Thread(() =>
        {
            try
            {
                OleInitialize(IntPtr.Zero); SHCreateItemFromParsingName(d, IntPtr.Zero, new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), out var item);
                var target = (IDropTarget)((IShellItem)item).BindToHandler(IntPtr.Zero, new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"), new Guid("00000122-0000-0000-C000-000000000046")); // BHID_SFUIObject → drop target
                var data = new DragOut(_v, _v.List(2)); int e = 1; target.DragEnter(data, 1, 0, ref e); Assert.Equal(1, e & 1); e = 1; target.Drop(data, 0, 0, ref e);
                var until = DateTime.UtcNow.AddSeconds(20); while (DateTime.UtcNow < until && (data.IsBusy || !File.Exists(Path.Combine(d, "zero")))) { System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background); Thread.Sleep(20); }
            }
            catch (Exception x) { err = x; }
        }); th.SetApartmentState(ApartmentState.STA); th.Start(); Assert.True(th.Join(30_000)); if (err != null) throw new Exception("drop failed", err);
        Assert.Equal(a, File.ReadAllBytes(Path.Combine(d, "Album", "one.jpg"))); Assert.Equal(b, File.ReadAllBytes(Path.Combine(d, "Album", "Raw", "two_.jpg"))); Assert.True(File.Exists(Path.Combine(d, "zero")));
    }
}
