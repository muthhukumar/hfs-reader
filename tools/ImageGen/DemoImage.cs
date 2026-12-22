using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Hfs.Core;

namespace ImageGen;

/// <summary>Builds a disk image full of made-up files, for trying the app and for screenshots.</summary>
public static class DemoImage
{
    public static int Run(string[] args)
    {
        if (args.Length < 1) { Console.WriteLine("usage: ImageGen <output.img> [size in MB, default 256] [files in the big folder, default 0]"); return 1; }
        if (args[0] == "--vhd") { VhdBuilder.Build(args[1]); return 0; }
        long mb = args.Length > 1 ? long.Parse(args[1]) : 256; int many = args.Length > 2 ? int.Parse(args[2]) : 0;
        using var dev = new MemoryDevice(new byte[mb << 20]);
        HfsFormatter.Format(dev, new("Atlas Backup", JournalBytes: 8 << 20, CatalogBytes: 4 << 20, ClumpBytes: 1 << 20));
        using var v = HfsVolume.Open(new SubDevice(dev, 0, dev.Length)); v.EnableEditing(); var r = new Random(4);
        var day = new DateTime(2024, 6, 3, 9, 0, 0, DateTimeKind.Utc);
        uint Dir(uint p, string n) => v.CreateFolder(p, n, day, day.AddDays(r.Next(400))).Id;
        void Put(uint p, string n, byte[] b) { day = day.AddHours(r.Next(1, 40)); v.CreateFile(p, n, new MemoryStream(b), b.Length, day, day); }
        byte[] Noise(int n) { var b = new byte[n]; r.NextBytes(b); return b; }
        uint photos = Dir(2, "Photos"), docs = Dir(2, "Documents"), music = Dir(2, "Music"), video = Dir(2, "Video projects"); Dir(2, "Archive 2019");
        foreach (var (album, n) in new[] { ("Iceland", 14), ("Kyoto in autumn", 9), ("Garden", 6) }) { uint a = Dir(photos, album); for (int i = 1; i <= n; i++) Put(a, $"{album.Split(' ')[0]} {i:00}.png", Scene(r, i % 4 == 0 ? 600 : 960, i % 4 == 0 ? 900 : 640)); }
        for (int i = 1; i <= 5; i++) Put(photos, $"Cover {i}.png", Scene(r, 900, 600));
        Put(docs, "Packing list.txt", Encoding.UTF8.GetBytes("Packing list\n\n- Rain jacket\n- Two pairs of wool socks\n- Camera, spare battery\n- Paper map (no signal on the east road)\n"));
        Put(docs, "Budget.csv", Encoding.UTF8.GetBytes("item,cost\nflights,410\ncar,385\ncabins,620\n")); Put(docs, "Café résumé — v2.pdf", Noise(240_000)); Put(docs, "Lease: draft?.docx".Replace(":", " -"), Noise(88_000)); Put(docs, "日本語のメモ.txt", Encoding.UTF8.GetBytes("こんにちは\n"));
        for (int i = 1; i <= 6; i++) Put(music, $"{i:00} Demo take.m4a", Noise(900_000 + i * 31_000)); Put(video, "Cut 3.mov", Noise(22_000_000)); Put(2, "Read me.txt", Encoding.UTF8.GetBytes("A demo volume with made-up files.\n")); Put(2, "Old backup.zip", Noise(3_400_000)); Put(2, ".hidden settings", Noise(300));
        if (many > 0) { uint big = Dir(2, "Big folder"); for (int i = 1; i <= many; i++) v.CreateFile(big, $"IMG_{i:00000}.txt", new MemoryStream([65]), 1); }
        v.CloseEditing(); using (var f = new FileStream(args[0], FileMode.CreateNew)) f.Write(dev.Data);
        var c = v.Check(); Console.WriteLine($"{args[0]}: {c}"); return c.IsHealthy ? 0 : 1;
    }

    private static byte[] Scene(Random r, int w, int h)
    {
        double hue = r.NextDouble(); double[] phase = [.. Enumerable.Range(0, 5).Select(_ => r.NextDouble() * 6)]; double sx = w * (0.2 + 0.6 * r.NextDouble()), sy = h * (0.18 + 0.2 * r.NextDouble()), sr = h * 0.06;
        (double, double, double) Hsv(double hh, double s, double b) { hh = (hh % 1 + 1) % 1 * 6; double f = hh - (int)hh, p = b * (1 - s), q = b * (1 - s * f), t = b * (1 - s * (1 - f)); return (int)hh switch { 0 => (b, t, p), 1 => (q, b, p), 2 => (p, b, t), 3 => (p, q, b), 4 => (t, p, b), _ => (b, p, q) }; }
        var raw = new byte[(w * 3 + 1) * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            double t = (double)y / h; var c = Hsv(hue + t * 0.12, 0.55 - t * 0.35, 0.45 + t * 0.5); if ((x - sx) * (x - sx) + (y - sy) * (y - sy) < sr * sr) c = (1, 0.95, 0.8);
            for (int k = 0; k < 5; k++) { double u = (double)x / w * 6, top = 0.42 + k * 0.12 + 0.05 * Math.Sin(u * (1 + k * 0.4) + phase[k]) + 0.02 * Math.Sin(u * 3.7 + phase[k] * 2); if (t > top) c = Hsv(hue + 0.45 + k * 0.02, 0.35 + k * 0.05, 0.55 - k * 0.1); }
            int o = y * (w * 3 + 1) + 1 + x * 3; raw[o] = (byte)(c.Item1 * 255); raw[o + 1] = (byte)(c.Item2 * 255); raw[o + 2] = (byte)(c.Item3 * 255);
        }
        var z = new MemoryStream(); using (var d = new ZLibStream(z, CompressionLevel.Fastest, true)) d.Write(raw);
        var png = new MemoryStream(); png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string n, byte[] data) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, data.Length); png.Write(b); byte[] body = [.. Encoding.ASCII.GetBytes(n), .. data]; png.Write(body); uint crc = 0xFFFFFFFF; foreach (byte x in body) { crc ^= x; for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1; } BinaryPrimitives.WriteUInt32BigEndian(b, ~crc); png.Write(b); }
        var hd = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(hd, w); BinaryPrimitives.WriteInt32BigEndian(hd.AsSpan(4), h); hd[8] = 8; hd[9] = 2;
        Chunk("IHDR", hd); Chunk("IDAT", z.ToArray()); Chunk("IEND", []); return png.ToArray();
    }
}
