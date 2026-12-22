using System.Buffers.Binary;

namespace Hfs.Core;

/// <summary>
/// The HFS+ journal: a ring of transactions. A transaction is written to the ring and made durable before
/// any block it covers changes in place, so an interruption leaves either the old or the new state.
/// </summary>
internal sealed class Journal
{
    private const uint Magic = 0x4A4E4C78, Endian = 0x12345678;
    private const int HeaderChecksumLength = 44, FirstHeader = 2, CheckChecksums = 1;
    private readonly IBlockDevice _dev;
    private readonly long _base;
    private readonly byte[] _header;
    private readonly bool _little;
    private long _start, _end;
    private readonly long _size;
    private readonly int _blhdr;
    public int BlockUnit { get; }
    private uint _seq;

    public bool IsClean => Wrap(_start) == Wrap(_end);
    public long Capacity => (_size - BlockUnit) / 2;
    public static uint Checksum(ReadOnlySpan<byte> b)
    {
        uint c = 0;
        foreach (byte x in b) c = (c << 8) ^ (c + x);
        return ~c;
    }

    private Journal(IBlockDevice dev, long offset, long size)
    {
        _dev = dev; _base = offset;
        var h = new byte[Math.Max(512, dev.SectorSize)];
        dev.Read(offset, h);
        _little = BinaryPrimitives.ReadUInt32LittleEndian(h) == Magic;
        if (!_little && BinaryPrimitives.ReadUInt32BigEndian(h) != Magic) throw new HfsException("The drive's journal is in a format this app doesn't recognise.");
        if (U32(h, 4) != Endian) throw new HfsException("The drive's journal header is damaged.");
        _start = I64(h, 8); _end = I64(h, 16); _size = I64(h, 24); _blhdr = (int)U32(h, 32); BlockUnit = (int)U32(h, 40); _seq = U32(h, 44);
        uint stored = U32(h, 36);
        var copy = h.AsSpan(0, HeaderChecksumLength).ToArray(); copy.AsSpan(36, 4).Clear();
        if (Checksum(copy) != stored) throw new HfsException("The drive's journal header is damaged.");
        if (BlockUnit is < 512 or > 65536 || (BlockUnit & (BlockUnit - 1)) != 0 || _size < 64 * 1024 || _size > size || _size % BlockUnit != 0
            || _blhdr < 512 || _blhdr > 1 << 20 || _blhdr % 512 != 0
            || _start < BlockUnit || _start > _size || _end < BlockUnit || _end > _size || _start % 512 != 0 || _end % 512 != 0)
            throw new HfsException("The drive's journal header is damaged.");
        _header = new byte[BlockUnit];
        dev.Read(offset, _header);
    }

    public static Journal Open(IBlockDevice dev, long infoBlockOffset)
    {
        var jib = new byte[512];
        dev.Read(infoBlockOffset, jib);
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(jib);
        if ((flags & 2) != 0) throw new HfsException("The journal is stored on another drive.");
        if ((flags & 1) == 0) throw new HfsException("The drive's journal can't be located.");
        if ((flags & 4) != 0) throw new HfsException("The journal hasn't been set up yet. Connect the drive to a Mac once first.");
        long offset = BinaryPrimitives.ReadInt64BigEndian(jib.AsSpan(36)), size = BinaryPrimitives.ReadInt64BigEndian(jib.AsSpan(44));
        if (offset <= 0 || size <= 0 || offset > dev.Length - size) throw new HfsException("The drive's journal location is invalid.");
        return new Journal(dev, offset, size);
    }

    private uint U32(ReadOnlySpan<byte> b, int o) => _little ? BinaryPrimitives.ReadUInt32LittleEndian(b[o..]) : BinaryPrimitives.ReadUInt32BigEndian(b[o..]);
    private long I64(ReadOnlySpan<byte> b, int o) => _little ? BinaryPrimitives.ReadInt64LittleEndian(b[o..]) : BinaryPrimitives.ReadInt64BigEndian(b[o..]);
    private ushort U16(ReadOnlySpan<byte> b, int o) => _little ? BinaryPrimitives.ReadUInt16LittleEndian(b[o..]) : BinaryPrimitives.ReadUInt16BigEndian(b[o..]);
    private void U32(Span<byte> b, int o, uint v) { if (_little) BinaryPrimitives.WriteUInt32LittleEndian(b[o..], v); else BinaryPrimitives.WriteUInt32BigEndian(b[o..], v); }
    private void I64(Span<byte> b, int o, long v) { if (_little) BinaryPrimitives.WriteInt64LittleEndian(b[o..], v); else BinaryPrimitives.WriteInt64BigEndian(b[o..], v); }
    private void U16(Span<byte> b, int o, ushort v) { if (_little) BinaryPrimitives.WriteUInt16LittleEndian(b[o..], v); else BinaryPrimitives.WriteUInt16BigEndian(b[o..], v); }

    private long Wrap(long p) => p >= _size ? BlockUnit + (p - _size) : p;

    private void ReadRing(ref long pos, Span<byte> into)
    {
        while (into.Length > 0)
        {
            pos = Wrap(pos);
            int n = (int)Math.Min(into.Length, _size - pos);
            _dev.Read(_base + pos, into[..n]); into = into[n..]; pos += n;
        }
        pos = Wrap(pos);
    }
    private void WriteRing(ref long pos, ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            pos = Wrap(pos);
            int n = (int)Math.Min(data.Length, _size - pos);
            _dev.Write(_base + pos, data[..n]); data = data[n..]; pos += n;
        }
        pos = Wrap(pos);
    }

    /// <summary>
    /// Returns the blocks held by completed transactions, oldest first, following the same rules as macOS:
    /// bad or out-of-sequence transactions end the replay, and valid ones past the recorded end are included.
    /// </summary>
    public List<(long Offset, byte[] Data)> ReadPending()
    {
        var result = new List<(long, byte[])>();
        if (IsClean) return result;
        long pos = Wrap(_start), end = Wrap(_end), travelled = 0; bool beyond = false; uint last = 0; int committed = 0;
        var hb = new byte[_blhdr];
        while (travelled < _size)
        {
            if (pos == end) { beyond = true; if (last == 0) break; }
            long at = pos, p = pos;
            ReadRing(ref p, hb);
            uint stored = U32(hb, 8); hb.AsSpan(8, 4).Clear();
            int max = U16(hb, 0), num = U16(hb, 2); uint used = U32(hb, 4), flags = U32(hb, 12), seq = U32(hb, 28);
            bool ok = Checksum(hb.AsSpan(0, 32)) == stored
                && (last == 0 || seq == 0 || seq == last || seq == last + 1)
                && num >= 1 && num <= max && 16 + num * 16 <= _blhdr;
            if (beyond && seq == 0) ok = false;
            // Everything gathered since the last transaction start belongs to one unit; drop it if it is incomplete.
            if (ok && (flags & FirstHeader) != 0) committed = result.Count;
            if (ok)
            {
                for (int i = 1; i < num && ok; i++)
                {
                    long bnum = I64(hb, 16 + i * 16); uint bsize = U32(hb, 24 + i * 16), sum = U32(hb, 28 + i * 16);
                    if (bsize == 0 || bsize > _size || bsize % 512 != 0 || bnum < -1) { ok = false; break; }
                    if (bnum == -1) { p = Wrap(p + bsize); continue; }
                    if (bnum > (_dev.Length - bsize) / BlockUnit) { ok = false; break; }
                    var data = new byte[bsize];
                    ReadRing(ref p, data);
                    if ((flags & CheckChecksums) != 0 && sum != 0 && Checksum(data) != sum) { ok = false; break; }
                    result.Add((bnum * BlockUnit, data));
                }
            }
            if (!ok)
            {
                if (!beyond && at == Wrap(_start)) throw new HfsException("The drive's journal is damaged, so recent changes on it can't be recovered here.");
                if (!beyond) result.RemoveRange(committed, result.Count - committed);
                else if (committed < result.Count && last != 0 && seq == last) result.RemoveRange(committed, result.Count - committed);
                break;
            }
            last = seq;
            if (used < _blhdr || used > _size) break;
            travelled += used; pos = Wrap(pos + used);
        }
        return result;
    }

    public void MarkClean() { _start = _end = Wrap(_end); WriteHeader(); }

    /// <summary>After an in-place replay: empty the ring, and jump the sequence so old transactions can't be picked up again.</summary>
    public void ResetAfterReplay()
    {
        _seq = (_seq + (uint)(_size / BlockUnit) + 7) & 0x00FFFFFF; if (_seq == 0) _seq = 1;
        _start = _end = BlockUnit; WriteHeader();
    }

    private void WriteHeader()
    {
        I64(_header, 8, _start); I64(_header, 16, _end); U32(_header, 44, _seq); U32(_header, 36, 0);
        U32(_header, 36, Checksum(_header.AsSpan(0, HeaderChecksumLength)));
        _dev.Write(_base, _header); _dev.Flush();
    }

    private int PerHeader => Math.Min(_blhdr / 16 - 1, 0x7FFF);
    public long SizeOf(IReadOnlyCollection<(long Offset, byte[] Data)> pages) =>
        pages.Sum(p => (long)p.Data.Length) + ((pages.Count + PerHeader - 2) / (PerHeader - 1)) * (long)_blhdr;

    /// <summary>Writes one transaction and returns once it is durable.</summary>
    public void Append(IReadOnlyList<(long Offset, byte[] Data)> pages)
    {
        if (!IsClean) throw new InvalidOperationException("journal not empty");
        if (SizeOf(pages) + BlockUnit > Capacity) throw new HfsException("This change is too large for the drive's journal. Try fewer or smaller items.");
        _seq = _seq == uint.MaxValue ? 1 : _seq + 1;
        long pos = Wrap(_end); _start = pos;
        int per = PerHeader - 1;
        for (int i = 0; i < pages.Count; i += per)
        {
            int n = Math.Min(per, pages.Count - i);
            var h = new byte[_blhdr];
            U16(h, 0, (ushort)PerHeader); U16(h, 2, (ushort)(n + 1));
            U32(h, 12, (uint)(CheckChecksums | (i == 0 ? FirstHeader : 0)));
            U32(h, 28, _seq);
            uint used = (uint)_blhdr;
            var body = new byte[pages.Skip(i).Take(n).Sum(p => p.Data.Length)]; int b = 0;
            for (int k = 0; k < n; k++)
            {
                var (off, data) = pages[i + k];
                I64(h, 32 + k * 16, off / BlockUnit); U32(h, 40 + k * 16, (uint)data.Length); U32(h, 44 + k * 16, Checksum(data));
                data.CopyTo(body, b); b += data.Length; used += (uint)data.Length;
            }
            U32(h, 4, used);
            U32(h, 8, Checksum(h.AsSpan(0, 32)));
            WriteRing(ref pos, h); WriteRing(ref pos, body);
        }
        long tail = pos;
        WriteRing(ref tail, new byte[BlockUnit]); // stops any scan past our end at leftovers from an earlier lap
        _dev.Flush();
        _end = pos;
        WriteHeader();
    }
}
