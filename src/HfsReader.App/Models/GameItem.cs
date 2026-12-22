using System.Windows.Media;
using HfsReader.Services;

namespace HfsReader.Models;

/// <summary>One row on the Steam games screen: installed on this PC, backed up on the drive, or both.</summary>
public sealed class GameItem(InstalledGame? pc, GameBackup? backup, ImageSource? art)
{
    public InstalledGame? Pc => pc; public GameBackup? Backup => backup; public ImageSource? Art => art; public bool HasArt => art != null;
    public string Name => (pc?.Info ?? backup!.Info).Name;
    private bool IsReady => pc?.Info.IsReady == true;
    public bool IsCurrent => pc != null && backup != null && pc.Info.Build == backup.Info.Build;
    public bool CanBackUp => IsReady && backup == null;
    public bool CanUpdate => IsReady && backup != null && !IsCurrent;
    public bool CanRestore => pc == null;
    public bool NeedsBackup => CanBackUp || CanUpdate;
    public string Status => pc == null ? "On the drive, not installed on this PC" : !IsReady ? "Steam is still installing or updating this game" : backup == null ? "Not backed up" : IsCurrent ? "Backed up" : "Backed up, but this PC has a different version";
    public string StatusBrush => pc == null ? "Info" : !IsReady ? "Text3" : backup == null ? "Text3" : IsCurrent ? "Mint" : "AccentInk";
    public string SizeText => Format.Bytes((pc?.Info ?? backup!.Info).Size);
    public string BackUpLabel => $"Back up {Name}"; public string UpdateLabel => $"Update backup of {Name}"; public string RestoreLabel => $"Restore {Name}";
}
