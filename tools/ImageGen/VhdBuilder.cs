using System.Buffers.Binary;
using System.Text;
using Hfs.Core;
namespace ImageGen;

/// <summary>Builds a small virtual disk (fixed VHD, GPT, one HFS+ partition) that Windows can attach as a real disk for testing.</summary>
public static class VhdBuilder
{
    public static void Build(string path)
    {
        const long size = 192L << 20, start = 2048 * 512, length = 160L << 20; long last = size / 512 - 1;
        using (var f = new FileStream(path, FileMode.CreateNew)) f.SetLength(size + 512);
        using var d = new FileDevice(path, true);
        var mbr = new byte[512]; mbr[450] = 0xEE; mbr[454] = 1; BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(458), (uint)last); mbr[510] = 0x55; mbr[511] = 0xAA; d.Write(0, mbr);
        var table = new byte[128 * 128]; new Guid("48465300-0000-11aa-aa11-00306543ecac").TryWriteBytes(table); Guid.NewGuid().TryWriteBytes(table.AsSpan(16));
        BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(32), start / 512); BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(40), (start + length) / 512 - 1); Encoding.Unicode.GetBytes("HFS test", table.AsSpan(56));
        var id = Guid.NewGuid();
        void Header(long at, long other, long entries)
        {
            var h = new byte[512]; "EFI PART"u8.CopyTo(h); var s = h.AsSpan(); BinaryPrimitives.WriteUInt32LittleEndian(s[8..], 0x10000); BinaryPrimitives.WriteUInt32LittleEndian(s[12..], 92);
            BinaryPrimitives.WriteInt64LittleEndian(s[24..], at); BinaryPrimitives.WriteInt64LittleEndian(s[32..], other); BinaryPrimitives.WriteInt64LittleEndian(s[40..], 34); BinaryPrimitives.WriteInt64LittleEndian(s[48..], last - 33); id.TryWriteBytes(s[56..]);
            BinaryPrimitives.WriteInt64LittleEndian(s[72..], entries); BinaryPrimitives.WriteInt32LittleEndian(s[80..], 128); BinaryPrimitives.WriteInt32LittleEndian(s[84..], 128); BinaryPrimitives.WriteUInt32LittleEndian(s[88..], Crc(table)); BinaryPrimitives.WriteUInt32LittleEndian(s[16..], Crc(h.AsSpan(0, 92)));
            d.Write(at * 512, h); d.Write(entries * 512, table);
        }
        Header(1, last, 2); Header(last, 1, last - 32);
        HfsFormatter.Format(new SubDevice(d, start, length, true, false), new("Virtual Test"));
        var v = new byte[512]; "conectix"u8.CopyTo(v); var t = v.AsSpan(); BinaryPrimitives.WriteUInt32BigEndian(t[8..], 2); BinaryPrimitives.WriteUInt32BigEndian(t[12..], 0x10000); BinaryPrimitives.WriteUInt64BigEndian(t[16..], ulong.MaxValue);
        "hfsr"u8.CopyTo(t[28..]); "Wi2k"u8.CopyTo(t[36..]); BinaryPrimitives.WriteInt64BigEndian(t[40..], size); BinaryPrimitives.WriteInt64BigEndian(t[48..], size);
        long sectors = size / 512; BinaryPrimitives.WriteUInt16BigEndian(t[56..], (ushort)(sectors / (16 * 63))); t[58] = 16; t[59] = 63; BinaryPrimitives.WriteUInt32BigEndian(t[60..], 2); Guid.NewGuid().TryWriteBytes(t[68..]);
        uint sum = 0; foreach (byte b in v) sum += b; BinaryPrimitives.WriteUInt32BigEndian(t[64..], ~sum); d.Write(size, v); d.Flush();
    }
    private static uint Crc(ReadOnlySpan<byte> b) { uint c = ~0u; foreach (byte x in b) { c ^= x; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? c >> 1 ^ 0xEDB88320 : c >> 1; } return ~c; }
}
