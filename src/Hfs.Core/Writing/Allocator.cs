using System.Buffers.Binary;
using System.Numerics;

namespace Hfs.Core;

/// <summary>In-memory copy of the allocation bitmap. A set bit is a used block.</summary>
internal sealed class Allocator(byte[] bitmap, uint totalBlocks)
{
    public byte[] Bitmap => bitmap;
    public bool IsUsed(uint b) => (bitmap[b >> 3] & (0x80 >> (int)(b & 7))) != 0;

    public long CountFree() { long n = 0; foreach (var r in FreeRuns(0, totalBlocks)) n += r.Count; return n; }

    public void Set(Extent e, bool used)
    {
        if (e.Start >= totalBlocks || e.Count > totalBlocks - e.Start) throw BNode.Damaged();
        for (uint b = e.Start; b < e.End;)
        {
            if ((b & 7) == 0 && e.End - b >= 8)
            {
                if (bitmap[b >> 3] != (used ? 0 : 0xFF)) throw Mismatch();
                bitmap[b >> 3] = used ? (byte)0xFF : (byte)0; b += 8; continue;
            }
            if (IsUsed(b) == used) throw Mismatch();
            bitmap[b >> 3] ^= (byte)(0x80 >> (int)(b & 7)); b++;
        }
    }
    private static HfsException Mismatch() => new("The drive's free-space map doesn't match its files. Run First Aid on a Mac.");

    private uint Next(uint from, uint to, bool used)
    {
        ulong skip = used ? 0 : ulong.MaxValue;
        while (from < to)
        {
            if ((from & 63) == 0 && to - from >= 64)
            {
                ulong w = BinaryPrimitives.ReadUInt64BigEndian(bitmap.AsSpan((int)(from >> 3)));
                if (w == skip) { from += 64; continue; }
                return from + (uint)BitOperations.LeadingZeroCount(used ? w : ~w);
            }
            if (IsUsed(from) == used) return from;
            from++;
        }
        return to;
    }

    public IEnumerable<Extent> FreeRuns(uint from, uint to)
    {
        while (true)
        {
            uint s = Next(from, to, false);
            if (s >= to) yield break;
            uint e = Next(s, to, true);
            yield return new(s, e - s);
            from = e;
        }
    }

    /// <summary>One free run of at least <paramref name="count"/> blocks near the hint, or null.</summary>
    public Extent? FindContiguous(uint count, uint hint)
    {
        if (hint >= totalBlocks) hint = 0;
        foreach (var r in FreeRuns(hint, totalBlocks)) if (r.Count >= count) return new(r.Start, count);
        foreach (var r in FreeRuns(0, totalBlocks)) { if (r.Start >= hint) break; if (r.Count >= count) return new(r.Start, count); }
        return null;
    }

    /// <summary>Free space for a file: one run if possible, otherwise the largest pieces available.</summary>
    public List<Extent>? Find(uint count, uint hint)
    {
        if (count == 0) return [];
        if (FindContiguous(count, hint) is { } one) return [one];
        var picked = new List<Extent>(); uint left = count;
        foreach (var r in FreeRuns(0, totalBlocks).OrderByDescending(r => r.Count))
        {
            uint n = Math.Min(left, r.Count); picked.Add(new(r.Start, n)); left -= n;
            if (left == 0) { picked.Sort((a, b) => a.Start.CompareTo(b.Start)); return picked; }
        }
        return null;
    }
}
