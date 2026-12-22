using System.Windows.Media;
using Hfs.Core;
using HfsReader.Services;

namespace HfsReader.Models;

/// <summary>One row on the Steam games screen: installed on this PC, backed up on the drive, or both.</summary>
public sealed class GameItem(InstalledGame? pc, GameBackup? backup, ImageSource? art, HfsEntry? copy = null, string? copyIn = null)
{
    public InstalledGame? Pc => pc; public GameBackup? Backup => backup; public HfsEntry? Copy => copy; public ImageSource? Art => art; public bool HasArt => art != null;
    public string Name => (pc?.Info ?? backup!.Info).Name;
    private bool IsReady => pc?.Info.IsReady == true;
    public bool IsCurrent => pc != null && backup != null && pc.Info.Build == backup.Info.Build;
    public bool CanBackUp => IsReady && backup == null && copy == null;
    public bool CanAdopt => IsReady && backup == null && copy != null;
    public bool CanUpdate => IsReady && backup != null && !IsCurrent;
    public bool CanRestore => pc == null;
    public bool NeedsBackup => CanBackUp || CanUpdate || CanAdopt;
    public string Status => pc == null ? "On the drive, not installed on this PC" : !IsReady ? "Steam is still installing or updating this game" : backup == null ? copy != null ? $"Already copied to “{copyIn}” on the drive" : "Not backed up" : IsCurrent ? "Backed up" : "Backed up, but this PC has a different version";
    public string StatusBrush => pc == null ? "Info" : !IsReady ? "Text3" : backup == null ? copy != null ? "Info" : "Text3" : IsCurrent ? "Mint" : "AccentInk";
    public string SizeText => Format.Bytes((pc?.Info ?? backup!.Info).Size);
    public string BackUpLabel => $"Back up {Name}"; public string UpdateLabel => $"Update backup of {Name}"; public string AdoptLabel => $"Use the copy of {Name}"; public string RestoreLabel => $"Restore {Name}";
}
