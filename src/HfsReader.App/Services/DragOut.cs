using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Hfs.Core;

namespace HfsReader.Services;

/// <summary>
/// Offers drive items to Explorer as virtual files: names and sizes first, then each file's bytes only when it is dropped or pasted.
/// </summary>
public sealed class DragOut : System.Runtime.InteropServices.ComTypes.IDataObject, DragOut.IAsyncData
{
    private static readonly short Descriptor = Reg("FileGroupDescriptorW"), Contents = Reg("FileContents"), Effect = Reg("Preferred DropEffect"), Own = Reg("HFS Reader Items");
    private readonly HfsVolume _vol; private readonly IReadOnlyList<HfsEntry> _top; private List<(HfsEntry Entry, string Path)>? _all; private bool _async, _busy;
    public DragOut(HfsVolume vol, IReadOnlyList<HfsEntry> entries) { _vol = vol; _top = entries; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClipboardFormatW(string n);
    [DllImport("ole32.dll")] private static extern int DoDragDrop(System.Runtime.InteropServices.ComTypes.IDataObject d, IDropSource s, int allowed, out int effect);
    [DllImport("ole32.dll")] private static extern int OleSetClipboard(System.Runtime.InteropServices.ComTypes.IDataObject? d);
    [DllImport("shell32.dll")] private static extern int SHCreateStdEnumFmtEtc(uint n, [In] FORMATETC[] f, out IEnumFORMATETC e);
    private static short Reg(string n) => unchecked((short)RegisterClipboardFormatW(n));

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropSource { [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool esc, int keys); [PreserveSig] int GiveFeedback(int effect); }
    [ComImport, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAsyncData
    {
        void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool on); void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool on);
        void StartOperation(IBindCtx? ctx); void InOperation([MarshalAs(UnmanagedType.Bool)] out bool busy); void EndOperation(int hr, IBindCtx? ctx, uint effects);
    }
    private sealed class Source : IDropSource
    {
        public int QueryContinueDrag(bool esc, int keys) => esc ? 0x40101 : (keys & 3) == 0 ? 0x40100 : 0; // cancel / drop / continue
        public int GiveFeedback(int effect) => 0x40102; // default cursors
    }

    /// <summary>Set while a drag that began in this window is in progress.</summary>
    public static DragOut? Current { get; private set; }
    public static DragOut? OnClipboard { get; private set; }
    public HfsVolume Volume => _vol;
    public IReadOnlyList<HfsEntry> Entries => _top;
    public bool IsBusy => _busy;

    public void Drag(bool allowMove) { Current = this; try { DoDragDrop(this, new Source(), allowMove ? 3 : 1, out _); } finally { Current = null; } }
    public void Copy() { if (OleSetClipboard(this) == 0) OnClipboard = this; }
    /// <summary>Takes our items off the clipboard before their drive goes away.</summary>
    public static void ClearClipboard(HfsVolume v) { if (OnClipboard?._vol == v) { if (System.Windows.Clipboard.ContainsData("HFS Reader Items")) OleSetClipboard(null); OnClipboard = null; } }

    private List<(HfsEntry Entry, string Path)> All()
    {
        if (_all != null) return _all;
        var list = new List<(HfsEntry, string)>();
        void Add(HfsEntry e, string dir, HashSet<string> taken, int depth)
        {
            if (e.Kind == EntryKind.Symlink || depth > 60) return;
            string n = HfsText.ToWindowsName(e.DiskName), u = n; for (int i = 2; !taken.Add(u); i++) u = $"{Path.GetFileNameWithoutExtension(n)} {i}{Path.GetExtension(n)}";
            string p = dir.Length == 0 ? u : dir + "\\" + u; if (p.Length > 259) return; // the shell's limit for virtual files
            list.Add((e, p)); if (!e.IsFolder) return;
            var inner = new HashSet<string>(StringComparer.OrdinalIgnoreCase); foreach (var c in _vol.List(e.ContentId)) Add(c, p, inner, depth + 1);
        }
        var top = new HashSet<string>(StringComparer.OrdinalIgnoreCase); foreach (var e in _top) Add(e, "", top, 0);
        return _all = list;
    }

    private static FORMATETC F(short cf, TYMED t) => new() { cfFormat = cf, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = t };
    public IEnumFORMATETC EnumFormatEtc(DATADIR dir)
    {
        if (dir != DATADIR.DATADIR_GET) throw new NotImplementedException();
        FORMATETC[] f = [F(Descriptor, TYMED.TYMED_HGLOBAL), F(Contents, TYMED.TYMED_ISTREAM), F(Effect, TYMED.TYMED_HGLOBAL), F(Own, TYMED.TYMED_HGLOBAL)];
        Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)f.Length, f, out var e)); return e;
    }
    public int QueryGetData(ref FORMATETC f) => (f.cfFormat == Contents && (f.tymed & TYMED.TYMED_ISTREAM) != 0) || ((f.cfFormat == Descriptor || f.cfFormat == Effect || f.cfFormat == Own) && (f.tymed & TYMED.TYMED_HGLOBAL) != 0) ? 0 : unchecked((int)0x80040064);

    public void GetData(ref FORMATETC f, out STGMEDIUM m)
    {
        m = default;
        if (QueryGetData(ref f) != 0) Marshal.ThrowExceptionForHR(unchecked((int)0x80040064));
        try
        {
            if (f.cfFormat == Contents)
            {
                var all = All(); if (f.lindex < 0 || f.lindex >= all.Count) Marshal.ThrowExceptionForHR(unchecked((int)0x80040068));
                var e = all[f.lindex].Entry; m.tymed = TYMED.TYMED_ISTREAM;
                m.unionmember = Marshal.GetComInterfaceForObject<ComStream, IStream>(new ComStream(e.IsFolder ? Stream.Null : _vol.OpenRead(e))); return;
            }
            byte[] b = f.cfFormat == Descriptor ? Describe() : BitConverter.GetBytes(1);
            m.tymed = TYMED.TYMED_HGLOBAL; m.unionmember = Marshal.AllocHGlobal(b.Length); Marshal.Copy(b, 0, m.unionmember, b.Length);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { Marshal.ThrowExceptionForHR(unchecked((int)0x8003001E)); }
    }
    private byte[] Describe()
    {
        var all = All(); const int size = 592; var b = new byte[4 + all.Count * size]; BitConverter.TryWriteBytes(b, all.Count);
        for (int i = 0; i < all.Count; i++)
        {
            var (e, path) = all[i]; var d = b.AsSpan(4 + i * size, size); bool time = e.Modified is { Year: >= 1980 };
            BitConverter.TryWriteBytes(d, 0x4000u | 0x4 | (e.IsFolder ? 0 : 0x40u) | (time ? 0x20u : 0)); // progress UI, attributes, size, write time
            BitConverter.TryWriteBytes(d[36..], e.IsFolder ? 0x10u : 0x80u);
            if (time) BitConverter.TryWriteBytes(d[56..], e.Modified!.Value.ToFileTimeUtc());
            BitConverter.TryWriteBytes(d[64..], (uint)(e.Size >> 32)); BitConverter.TryWriteBytes(d[68..], (uint)e.Size);
            System.Text.Encoding.Unicode.GetBytes(path, d[72..]);
        }
        return b;
    }
    public void GetDataHere(ref FORMATETC f, ref STGMEDIUM m) => throw new NotImplementedException();
    public int GetCanonicalFormatEtc(ref FORMATETC i, out FORMATETC o) { o = i; o.ptd = IntPtr.Zero; return 0x40130; }
    public void SetData(ref FORMATETC f, ref STGMEDIUM m, bool release) { if (release) ReleaseStgMedium(ref m); }
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM m);
    public int DAdvise(ref FORMATETC f, ADVF a, IAdviseSink s, out int c) { c = 0; return unchecked((int)0x80040003); }
    public void DUnadvise(int c) => throw new NotImplementedException();
    public int EnumDAdvise(out IEnumSTATDATA? e) { e = null; return unchecked((int)0x80040003); }
    public void SetAsyncMode(bool on) => _async = on;
    public void GetAsyncMode(out bool on) => on = true;
    public void StartOperation(IBindCtx? c) => _busy = true;
    public void InOperation(out bool b) => b = _busy;
    public void EndOperation(int hr, IBindCtx? c, uint e) => _busy = false;
}

/// <summary>Read-only COM stream over a drive file.</summary>
internal sealed class ComStream(Stream s) : IStream
{
    public void Read(byte[] pv, int cb, IntPtr read)
    {
        int total = 0, n;
        try { while (total < cb && (n = s.Read(pv, total, cb - total)) > 0) total += n; }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { Marshal.ThrowExceptionForHR(unchecked((int)0x8003001E)); }
        if (read != IntPtr.Zero) Marshal.WriteInt32(read, total);
    }
    public void Seek(long move, int origin, IntPtr pos) { long p = s.Seek(move, (SeekOrigin)origin); if (pos != IntPtr.Zero) Marshal.WriteInt64(pos, p); }
    public void Stat(out STATSTG st, int flag) => st = new() { type = 2, cbSize = s.Length };
    public void CopyTo(IStream to, long cb, IntPtr r, IntPtr w)
    {
        var b = new byte[1 << 20]; long done = 0; int n; while (done < cb && (n = s.Read(b, 0, (int)Math.Min(b.Length, cb - done))) > 0) { to.Write(b, n, IntPtr.Zero); done += n; }
        if (r != IntPtr.Zero) Marshal.WriteInt64(r, done); if (w != IntPtr.Zero) Marshal.WriteInt64(w, done);
    }
    public void Clone(out IStream? c) { c = null; throw new NotImplementedException(); }
    public void Commit(int f) { }
    public void Revert() { }
    public void LockRegion(long o, long c, int t) => throw new NotImplementedException();
    public void UnlockRegion(long o, long c, int t) => throw new NotImplementedException();
    public void SetSize(long n) => throw new NotImplementedException();
    public void Write(byte[] b, int c, IntPtr w) => throw new NotImplementedException();
}
