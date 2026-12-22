using System.Buffers.Binary;
using System.IO;
using System.Text;
using Hfs.Core;

namespace HfsReader.Services;

/// <summary>Opens raw disk images: a bare HFS+ volume, or a disk with a GPT or Apple partition map.</summary>
public static class Images
{
    public static IBlockDevice Open(string path)
    {
        var f = new FileDevice(path);
        try
        {
            if (f.Length < 65536) throw new HfsException("This file is too small to be a disk image.");
            var tail = new byte[4]; f.Read(f.Length - 512, tail);
            var h = new byte[4096]; f.Read(0, h);
            if (tail.AsSpan().SequenceEqual("koly"u8) && !VolumeHeader.HasSignature(h.AsSpan(1024)) && FindHfs(f, h) == null) throw new HfsException("This is a compressed .dmg file, which this app can't open.");
            return VolumeHeader.HasSignature(h.AsSpan(1024)) || FindHfs(f, h) is not { } p ? f : new SubDevice(f, p.Start, p.Length);
        }
        catch { f.Dispose(); throw; }
    }
    private static (long Start, long Length)? FindHfs(IBlockDevice d, byte[] h)
    {
        if (h.AsSpan(512, 8).SequenceEqual("EFI PART"u8))
        {
            long at = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(512 + 72)) * 512; int n = Math.Min(256, BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(512 + 80))), size = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(512 + 84));
            if (size is < 128 or > 4096) return null;
            var e = new byte[size];
            for (int i = 0; i < n && at + (i + 1L) * size <= d.Length; i++)
            {
                d.Read(at + (long)i * size, e); if (new Guid(e.AsSpan(0, 16)) != new Guid("48465300-0000-11aa-aa11-00306543ecac")) continue;
                long s = BinaryPrimitives.ReadInt64LittleEndian(e.AsSpan(32)) * 512, end = (BinaryPrimitives.ReadInt64LittleEndian(e.AsSpan(40)) + 1) * 512; if (s > 0 && end > s && end <= d.Length) return (s, end - s);
            }
        }
        else if (h[512] == 'P' && h[513] == 'M')
        {
            uint n = Math.Min(64, BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(516))); var e = new byte[512];
            for (uint i = 1; i <= n && (i + 1) * 512 <= d.Length; i++)
            {
                d.Read(i * 512, e); if (!Encoding.ASCII.GetString(e, 48, 32).StartsWith("Apple_HFS")) continue;
                long s = BinaryPrimitives.ReadUInt32BigEndian(e.AsSpan(8)) * 512L, len = BinaryPrimitives.ReadUInt32BigEndian(e.AsSpan(12)) * 512L; if (len > 0 && s + len <= d.Length) return (s, len);
            }
        }
        return null;
    }
}
