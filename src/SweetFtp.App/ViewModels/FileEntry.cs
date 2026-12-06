using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using SweetFtp.Core.Models;
using SweetFtp.Core.Utilities;

namespace SweetFtp.App.ViewModels;

public enum EntryKind
{
    Parent,
    Drive,
    Directory,
    File,
    Link,
}

/// <summary>A row in the local or remote file list.</summary>
public sealed partial class FileEntry : ObservableObject
{
    public required string Name { get; init; }

    public required string FullPath { get; init; }

    public EntryKind Kind { get; init; }

    public long Size { get; init; }

    public DateTime? Modified { get; init; }

    public string? Permissions { get; init; }

    public string? Owner { get; init; }

    public bool IsHidden { get; init; }

    /// <summary>Free-form text shown in the size column for drives.</summary>
    public string? Description { get; init; }

    public RemoteItem? Remote { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompareBrush), nameof(CompareTooltip))]
    public partial CompareStatus CompareStatus { get; set; }

    public bool IsDirectory => Kind is EntryKind.Directory or EntryKind.Drive or EntryKind.Parent;

    public bool IsParent => Kind == EntryKind.Parent;

    /// <summary>True for entries that can be transferred, renamed or deleted.</summary>
    public bool IsRealEntry => Kind is EntryKind.Directory or EntryKind.File or EntryKind.Link;

    public string Glyph => Kind switch
    {
        EntryKind.Parent => "",
        EntryKind.Drive => "",
        EntryKind.Directory => "",
        EntryKind.Link => "",
        _ => FileGlyph(Name),
    };

    public Brush GlyphBrush => Kind is EntryKind.Directory or EntryKind.Parent ? Brushes.Folder : Brushes.Secondary;

    public string SizeText => Kind switch
    {
        EntryKind.File or EntryKind.Link => SizeFormatter.Format(Size),
        EntryKind.Drive => Description ?? string.Empty,
        _ => string.Empty,
    };

    public string TypeText => Kind switch
    {
        EntryKind.Parent => string.Empty,
        EntryKind.Drive => "Drive",
        EntryKind.Directory => "Folder",
        EntryKind.Link => "Link",
        _ => string.IsNullOrEmpty(Path.GetExtension(Name)) ? "File" : Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() + " file",
    };

    public string ModifiedText => Modified?.ToString("yyyy-MM-dd HH:mm") ?? string.Empty;

    public string PermissionsText => Permissions ?? string.Empty;

    public double RowOpacity => IsHidden ? 0.6 : 1.0;

    public Brush CompareBrush => CompareStatus switch
    {
        CompareStatus.OnlyLocal or CompareStatus.OnlyRemote => Brushes.CompareOnlyHere,
        CompareStatus.LocalNewer or CompareStatus.RemoteNewer or CompareStatus.SizeDiffers => Brushes.CompareDifferent,
        CompareStatus.TypeMismatch => Brushes.CompareConflict,
        _ => Brushes.Transparent,
    };

    public string CompareTooltip => CompareStatus switch
    {
        CompareStatus.OnlyLocal => "Only exists locally",
        CompareStatus.OnlyRemote => "Only exists on the server",
        CompareStatus.LocalNewer => "Local file is newer",
        CompareStatus.RemoteNewer => "Server file is newer",
        CompareStatus.SizeDiffers => "Sizes differ",
        CompareStatus.TypeMismatch => "File on one side, folder on the other",
        CompareStatus.Same => "Identical",
        _ => string.Empty,
    };

    public LocalItem ToLocalItem() => new(Name, FullPath, IsDirectory, Size, Modified?.ToUniversalTime() ?? DateTime.MinValue);

    private static string FileGlyph(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" => "",
        ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => "",
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "",
        ".zip" or ".rar" or ".7z" or ".gz" or ".tar" or ".tgz" or ".bz2" or ".xz" => "",
        ".cs" or ".js" or ".ts" or ".py" or ".php" or ".html" or ".htm" or ".css" or ".json" or ".xml" or ".sh" or ".java" or ".go" or ".rs" or ".c" or ".cpp" or ".h" => "",
        ".exe" or ".msi" or ".dll" or ".bat" or ".cmd" or ".ps1" => "",
        ".pdf" => "",
        _ => "",
    };

    /// <summary>Brushes are created lazily on the UI thread (they cannot be created on background threads).</summary>
    private static class Brushes
    {
        private static SolidColorBrush? _folder;
        private static SolidColorBrush? _secondary;
        private static SolidColorBrush? _onlyHere;
        private static SolidColorBrush? _different;
        private static SolidColorBrush? _conflict;
        private static SolidColorBrush? _transparent;

        public static Brush Folder => _folder ??= new SolidColorBrush(ColorHelper.FromArgb(255, 0xF2, 0xB1, 0x3C));

        public static Brush Secondary => _secondary ??= new SolidColorBrush(ColorHelper.FromArgb(255, 0x8A, 0x8A, 0x9A));

        public static Brush CompareOnlyHere => _onlyHere ??= new SolidColorBrush(ColorHelper.FromArgb(255, 0x3C, 0xB3, 0x71));

        public static Brush CompareDifferent => _different ??= new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0x9F, 0x1C));

        public static Brush CompareConflict => _conflict ??= new SolidColorBrush(ColorHelper.FromArgb(255, 0xE5, 0x39, 0x35));

        public static Brush Transparent => _transparent ??= new SolidColorBrush(Colors.Transparent);
    }
}
