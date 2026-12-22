namespace Hfs.Core;

/// <summary>
/// All volume access goes through here. Holds blocks recovered from an unfinished journal (in memory) and
/// the pages changed by the current transaction, and commits those pages through the journal.
/// </summary>
internal sealed class Store(IBlockDevice dev) : IDisposable
{
    public const int Page = 4096;
    private readonly Dictionary<long, byte[]> _recovered = [];
    private readonly Dictionary<long, byte[]> _dirty = [];
    public IBlockDevice Device => dev;
    public bool HasRecovered => _recovered.Count > 0;
    public bool HasDirty => _dirty.Count > 0;
    /// <summary>Set when a commit failed part-way: the journal still holds the truth, so no further writes are allowed.</summary>
    public bool Faulted { get; private set; }

    private int PageLength(long page) => (int)Math.Min(Page, dev.Length - page * Page);

    public void Read(long offset, Span<byte> buffer)
    {
        if (_recovered.Count == 0 && _dirty.Count == 0) { dev.Read(offset, buffer); return; }
        while (buffer.Length > 0)
        {
            long page = offset / Page; int within = (int)(offset % Page), n = Math.Min(Page - within, buffer.Length);
            if (_dirty.TryGetValue(page, out var d) || _recovered.TryGetValue(page, out d)) d.AsSpan(within, n).CopyTo(buffer);
            else
            {
                while (n < buffer.Length && !_dirty.ContainsKey((offset + n) / Page) && !_recovered.ContainsKey((offset + n) / Page)) n = Math.Min(buffer.Length, n + Page);
                dev.Read(offset, buffer[..n]);
            }
            buffer = buffer[n..]; offset += n;
        }
    }

    private void Put(Dictionary<long, byte[]> into, long offset, ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            long page = offset / Page; int within = (int)(offset % Page), n = Math.Min(Page - within, data.Length);
            if (!into.TryGetValue(page, out var buf))
            {
                buf = new byte[PageLength(page)];
                if (n < buf.Length) Read(page * Page, buf);
                into[page] = buf;
            }
            data[..n].CopyTo(buf.AsSpan(within));
            data = data[n..]; offset += n;
        }
    }

    public void WriteMeta(long offset, ReadOnlySpan<byte> data) => Put(_dirty, offset, data);
    public void AddRecovered(long offset, ReadOnlySpan<byte> data) => Put(_recovered, offset, data);
    public void DiscardDirty() => _dirty.Clear();

    /// <summary>Writes straight to the device. Only valid for blocks that no on-disk structure refers to yet.</summary>
    public void WriteDirect(long offset, ReadOnlySpan<byte> data)
    {
        if (Faulted) throw new HfsException("Editing stopped after a write error. Reconnect the drive.");
        dev.Write(offset, data);
    }
    public void Flush() => dev.Flush();

    /// <summary>Applies recovered journal blocks in place. Repeating it after an interruption is harmless.</summary>
    public void ApplyRecovered()
    {
        foreach (var (page, data) in _recovered.OrderBy(p => p.Key)) dev.Write(page * Page, data);
        dev.Flush();
        _recovered.Clear();
    }

    public void Commit(Journal journal)
    {
        if (Faulted) throw new HfsException("Editing stopped after a write error. Reconnect the drive.");
        if (_dirty.Count == 0) return;
        var pages = _dirty.OrderBy(p => p.Key).Select(p => (p.Key * Page, p.Value)).ToList();
        if (journal.SizeOf(pages) + journal.BlockUnit > journal.Capacity) throw new HfsException("This change is too large for the drive's journal. Try fewer or smaller items.");
        try
        {
            journal.Append(pages);
            foreach (var (offset, data) in pages) dev.Write(offset, data);
            dev.Flush();
            journal.MarkClean();
        }
        catch { Faulted = true; throw; }
        _dirty.Clear();
    }
    public void Dispose() => dev.Dispose();
}
