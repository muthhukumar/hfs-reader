using System.IO;
using System.Windows.Media;
using Hfs.Core;
using HfsReader.Services;

namespace HfsReader.Models;

public enum FileType { Folder, Image, Video, Audio, Text, Archive, Document, Program, Link, Other }

/// <summary>One row or tile in the file view.</summary>
public sealed class EntryItem(HfsEntry entry, HfsVolume volume, TrashedItem? trashed = null, string? location = null) : Observable
{
    private static readonly Dictionary<string, FileType> Types = Build();
    private static Dictionary<string, FileType> Build()
    {
        var d = new Dictionary<string, FileType>(StringComparer.OrdinalIgnoreCase);
        void Add(FileType t, string exts) { foreach (var e in exts.Split(' ')) d["." + e] = t; }
        Add(FileType.Image, "jpg jpeg jpe png gif bmp tif tiff webp heic heif avif ico dng cr2 cr3 nef arw raf orf rw2");
        Add(FileType.Video, "mov mp4 m4v avi mkv wmv mpg mpeg mts m2ts 3gp webm"); Add(FileType.Audio, "mp3 m4a aac wav aif aiff flac ogg wma");
        Add(FileType.Text, "txt md csv json xml log ini yaml yml html htm css js ts py c cpp h cs java swift sh rtf plist srt tex");
        Add(FileType.Archive, "zip rar 7z tar gz bz2 xz dmg iso sitx pkg"); Add(FileType.Document, "pdf doc docx xls xlsx ppt pptx pages numbers key odt ods epub");
        Add(FileType.Program, "exe com bat cmd scr pif msi msp ps1 vbs vbe js jse wsf wsh hta lnk url reg cpl jar application appref-ms");
        return d;
    }
    public HfsEntry Entry => entry;
    public HfsVolume Volume => volume;
    public TrashedItem? Trashed => trashed;
    public string Name { get; } = entry.Name;
    public string Extension { get; } = Path.GetExtension(HfsText.ToWindowsName(entry.DiskName));
    public bool IsFolder => entry.IsFolder;
    public bool IsLocked => entry.IsLocked;
    public double Opacity => entry.IsHidden ? 0.55 : 1;
    public FileType Type => entry.IsFolder ? FileType.Folder : entry.Kind == EntryKind.Symlink ? FileType.Link : Types.GetValueOrDefault(Extension, FileType.Other);
    public string Kind => Type switch
    {
        FileType.Folder => "Folder", FileType.Link => "Mac link", FileType.Other => Extension.Length > 1 ? Extension[1..].ToUpperInvariant() + " file" : "File",
        FileType.Image or FileType.Video or FileType.Audio => $"{Extension[1..].ToUpperInvariant()} {Type.ToString().ToLowerInvariant()}",
        _ => Extension[1..].ToUpperInvariant() + (Type == FileType.Program ? " program" : " file"),
    };
    public string SizeText => entry.IsFolder ? Format.Items(entry.ItemCount) : Format.Bytes(entry.Size);
    public string ModifiedText => Format.When(trashed?.DeletedUtc ?? entry.Modified);
    public string? Location => location;
    public bool HasLocation => location != null;
    public string Subtitle => SizeText;
    public string IconKey => "Icon" + Type;
    public string IconBrushKey => Type switch { FileType.Folder => "Sky", FileType.Image => "Mint", FileType.Video => "Lilac", FileType.Audio => "Rose", FileType.Archive => "Sand", _ => "Slate" };

    private ImageSource? _thumb; private bool _asked;
    /// <summary>Loads on first display, so only visible tiles read from the drive.</summary>
    public ImageSource? Thumbnail
    {
        get { if (!_asked && Type == FileType.Image) { _asked = true; Thumbnails.Request(this, t => { _thumb = t; Raise(); Raise(nameof(HasThumbnail)); }); } return _thumb; }
    }
    public bool HasThumbnail => _thumb != null;
}
