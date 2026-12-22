using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HfsReader.Models;

namespace HfsReader.Services;

/// <summary>Decodes thumbnails and previews with the codecs Windows has. Kept in memory only, never saved.</summary>
public static class Thumbnails
{
    private static readonly SemaphoreSlim Slots = new(3); private static int _epoch;
    private const long MaxFile = 150_000_000;

    /// <summary>Drops queued work, for example when the user leaves a folder.</summary>
    public static void CancelPending() => Interlocked.Increment(ref _epoch);

    public static async void Request(EntryItem item, Action<ImageSource> done)
    {
        int epoch = Volatile.Read(ref _epoch);
        try
        {
            await Slots.WaitAsync();
            try { if (epoch != Volatile.Read(ref _epoch)) return; if (await Task.Run(() => Decode(item, 256, true)) is { } img) done(img); }
            finally { Slots.Release(); }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public static ImageSource? Decode(EntryItem item, int size, bool preferEmbedded)
    {
        if (item.Entry.Size is 0 or > MaxFile) return null;
        try
        {
            using var s = new BufferedStream(item.Volume.OpenRead(item.Entry), 1 << 18);
            var frame = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            int turn = Orientation(frame); BitmapSource? src = null;
            if (preferEmbedded) { try { src = frame.Thumbnail; } catch (Exception e) when (IsDecodeError(e)) { } if (src != null) src = new WriteableBitmap(src); }
            if (src == null)
            {
                s.Position = 0; var b = new BitmapImage(); b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (frame.PixelWidth > size || frame.PixelHeight > size) { if (frame.PixelWidth >= frame.PixelHeight) b.DecodePixelWidth = size; else b.DecodePixelHeight = size; }
                b.StreamSource = s; b.EndInit(); src = b;
            }
            if (turn != 0) src = new TransformedBitmap(src, new RotateTransform(turn));
            var ready = new WriteableBitmap(src); ready.Freeze(); return ready;
        }
        catch (Exception e) when (IsDecodeError(e)) { return null; }
    }
    private static bool IsDecodeError(Exception e) => e is NotSupportedException or FileFormatException or ArgumentException or IOException or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException or OutOfMemoryException or UnauthorizedAccessException;

    private static int Orientation(BitmapFrame f)
    {
        try
        {
            if (f.Metadata is BitmapMetadata m)
                foreach (var q in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
                    if (m.ContainsQuery(q) && m.GetQuery(q) is ushort o) return o switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
        }
        catch (Exception e) when (IsDecodeError(e)) { }
        return 0;
    }

    /// <summary>A small picture from a file on this PC, or null.</summary>
    public static ImageSource? FromFile(string path, int width)
    {
        try { using var s = File.OpenRead(path); var i = new BitmapImage(); i.BeginInit(); i.CacheOption = BitmapCacheOption.OnLoad; i.DecodePixelWidth = width; i.StreamSource = s; i.EndInit(); i.Freeze(); return i; }
        catch (Exception e) when (IsDecodeError(e)) { return null; }
    }

    public static string? TextPreview(EntryItem item)
    {
        if (item.Type != FileType.Text || item.Entry.Size > 20_000_000) return null;
        try
        {
            using var s = item.Volume.OpenRead(item.Entry); var b = new byte[Math.Min(item.Entry.Size, 32_000)]; s.ReadExactly(b);
            if (b.AsSpan().IndexOf((byte)0) >= 0 && !(b.Length > 1 && (b[0], b[1]) is (0xFF, 0xFE) or (0xFE, 0xFF))) return null;
            using var r = new StreamReader(new MemoryStream(b), System.Text.Encoding.UTF8, true); return r.ReadToEnd();
        }
        catch (IOException) { return null; }
    }
}
