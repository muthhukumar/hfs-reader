using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Hfs.Core;

namespace HfsReader.Helper;

internal enum Op : byte { Open = 1, Read, Write, Flush, EnableWrite, Close, Eject }

/// <summary>The elevated side: a tiny loop that serves sector access for partitions it has verified itself.</summary>
public static class HelperServer
{
    public const string Switch = "--disk-helper";
    private const int MaxTransfer = 8 << 20;

    public static int Run(string pipeName, int parentPid)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Anonymous);
        pipe.Connect(10_000);
        // Serve only the process that started us, and only if it is this same program.
        if (!Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != parentPid) return 2;
        using (var parent = Process.GetProcessById(parentPid))
            if (!string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 3;

        var open = new Dictionary<int, RawPartition>(); int nextId = 1;
        using var r = new BinaryReader(pipe, Encoding.UTF8, true); using var w = new BinaryWriter(pipe, Encoding.UTF8, true);
        var buffer = new byte[1 << 20];
        try
        {
            while (true)
            {
                var op = (Op)r.ReadByte(); int id = r.ReadInt32(); long offset = r.ReadInt64(); int length = r.ReadInt32(); long extra = r.ReadInt64();
                if (op is Op.Read or Op.Write && length is < 0 or > MaxTransfer) return 4;
                if (op is Op.Read or Op.Write && buffer.Length < length) buffer = new byte[length];
                if (op == Op.Write) pipe.ReadExactly(buffer, 0, length);
                try
                {
                    switch (op)
                    {
                        case Op.Open: // offset/extra = partition bounds, id = disk, length = partition number
                            var p = new RawPartition(new(id, length, offset, extra, MacFormat.Hfs, "", false)); open[nextId] = p;
                            w.Write((byte)0); w.Write(nextId++); w.Write(p.SectorSize); break;
                        case Op.Read: open[id].Read(offset, buffer.AsSpan(0, length)); w.Write((byte)0); w.Write(buffer, 0, length); break;
                        case Op.Write: open[id].Write(offset, buffer.AsSpan(0, length)); w.Write((byte)0); break;
                        case Op.Flush: open[id].Flush(); w.Write((byte)0); break;
                        case Op.EnableWrite: open[id].EnableWrite(); w.Write((byte)0); break;
                        case Op.Close: if (open.Remove(id, out var c)) c.Dispose(); w.Write((byte)0); break;
                        case Op.Eject:
                            if (DiskScanner.HoldsWindows(id) || !Native.Eject(id)) throw new HfsException("All changes are saved and this app has closed the drive, but Windows says something else is still using it. Eject it from the Windows taskbar, or shut down the PC before you unplug it.");
                            w.Write((byte)0); break;
                        default: return 5;
                    }
                }
                catch (Exception e) when (e is IOException or KeyNotFoundException or UnauthorizedAccessException) { w.Write((byte)1); w.Write(e.Message); }
                w.Flush();
            }
        }
        catch (Exception e) when (e is EndOfStreamException or IOException or ObjectDisposedException) { return 0; } // the app closed
        finally { foreach (var p in open.Values) p.Dispose(); }
    }
}

/// <summary>The app's side of the connection. Starts the helper on first use, which shows one Windows admin prompt.</summary>
public sealed class HelperClient : IDisposable
{
    private readonly object _gate = new();
    private NamedPipeServerStream? _pipe;
    private BinaryReader _r = null!; private BinaryWriter _w = null!;

    public bool IsConnected => _pipe is { IsConnected: true };

    private void EnsureStarted()
    {
        if (IsConnected) return;
        _pipe?.Dispose(); _pipe = null;
        string name = "hfsreader-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        var acl = new PipeSecurity();
        using (var me = WindowsIdentity.GetCurrent()) acl.AddAccessRule(new(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 1 << 20, 1 << 20, acl);
        try
        {
            Process? helper;
            try { helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{HelperServer.Switch} {name} {Environment.ProcessId}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }); }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223) { throw new HfsException("Windows needs your approval to read the drive directly. Choose Open again, then Yes."); }
            using var timeout = new CancellationTokenSource(20_000);
            try { pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { throw new HfsException("The disk helper didn't start."); }
            if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != helper!.Id) throw new HfsException("The disk helper couldn't be verified.");
            helper.Dispose();
        }
        catch { pipe.Dispose(); throw; }
        _pipe = pipe; _r = new(pipe, Encoding.UTF8, true); _w = new(pipe, Encoding.UTF8, true);
    }

    private void Send(Op op, int id, long offset, int length, long extra)
    {
        _w.Write((byte)op); _w.Write(id); _w.Write(offset); _w.Write(length); _w.Write(extra);
    }
    private void Status() { _w.Flush(); if (_r.ReadByte() != 0) throw new HfsException(_r.ReadString()); }
    private T Talk<T>(Func<T> f)
    {
        lock (_gate)
        {
            if (_pipe == null) throw new HfsException("The connection to the drive was closed.");
            try { return f(); }
            catch (HfsException) { throw; }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { _pipe.Dispose(); throw new HfsException("The connection to the drive was lost.", e); }
        }
    }

    public IBlockDevice Open(MacPartition p)
    {
        lock (_gate)
        {
            EnsureStarted();
            return Talk<IBlockDevice>(() => { Send(Op.Open, p.Disk, p.Offset, p.Number, p.Length); Status(); return new Remote(this, _r.ReadInt32(), _r.ReadInt32(), p.Length); });
        }
    }
    public void Eject(int disk) => Talk(() => { Send(Op.Eject, disk, 0, 0, 0); Status(); return 0; });
    public void Dispose() { lock (_gate) { _pipe?.Dispose(); _pipe = null; } }

    private sealed class Remote(HelperClient c, int id, int sector, long length) : IBlockDevice, IWriteSwitch
    {
        private const int Piece = 1 << 20;
        public long Length => length; public int SectorSize => sector; public bool CanWrite { get; private set; }
        public unsafe void Read(long offset, Span<byte> b)
        {
            fixed (byte* ptr = b)
            {
                byte* q = ptr; int total = b.Length;
                for (int i = 0; i < total; i += Piece)
                {
                    int n = Math.Min(Piece, total - i), at = i;
                    c.Talk(() => { c.Send(Op.Read, id, offset + at, n, 0); c.Status(); c._pipe!.ReadExactly(new Span<byte>(q + at, n)); return 0; });
                }
            }
        }
        public unsafe void Write(long offset, ReadOnlySpan<byte> b)
        {
            fixed (byte* ptr = b)
            {
                byte* q = ptr; int total = b.Length;
                for (int i = 0; i < total; i += Piece)
                {
                    int n = Math.Min(Piece, total - i), at = i;
                    c.Talk(() => { c.Send(Op.Write, id, offset + at, n, 0); c._w.Flush(); c._pipe!.Write(new ReadOnlySpan<byte>(q + at, n)); c.Status(); return 0; });
                }
            }
        }
        public void Flush() => c.Talk(() => { c.Send(Op.Flush, id, 0, 0, 0); c.Status(); return 0; });
        public void EnableWrite() { c.Talk(() => { c.Send(Op.EnableWrite, id, 0, 0, 0); c.Status(); return 0; }); CanWrite = true; }
        public void Dispose() { try { c.Talk(() => { c.Send(Op.Close, id, 0, 0, 0); c.Status(); return 0; }); } catch (HfsException) { } }
    }
}
