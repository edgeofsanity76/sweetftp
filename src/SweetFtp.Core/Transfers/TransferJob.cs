using CommunityToolkit.Mvvm.ComponentModel;
using SweetFtp.Core.Models;
using SweetFtp.Core.Utilities;

namespace SweetFtp.Core.Transfers;

public enum TransferDirection
{
    Upload,
    Download,
}

public enum TransferStatus
{
    Queued,
    Connecting,
    Transferring,

    /// <summary>All data has been sent; waiting for the server to confirm, then verifying and applying timestamps.</summary>
    Finishing,
    Completed,
    Failed,
    Cancelled,
    Skipped,
}

/// <summary>What to do when the destination file already exists.</summary>
public enum ConflictAction
{
    /// <summary>Ask the user (via <see cref="TransferQueue.ConflictResolver"/>).</summary>
    Ask,
    Overwrite,
    /// <summary>Overwrite only if the source is newer than the destination.</summary>
    OverwriteIfNewer,
    /// <summary>Overwrite if the size differs or the source is newer.</summary>
    OverwriteIfDifferent,
    /// <summary>Continue a partial transfer.</summary>
    Resume,
    Skip,
    /// <summary>Keep both: write to "name (1).ext".</summary>
    Rename,
}

/// <summary>
/// A single file (or empty directory) transfer. Properties are updated on the queue's
/// synchronization context so they can be bound directly to UI.
/// </summary>
public sealed partial class TransferJob : ObservableObject
{
    public TransferJob(SiteProfile site, TransferDirection direction, string localPath, string remotePath, long totalBytes, bool isDirectory = false)
    {
        Site = site;
        Direction = direction;
        LocalPath = localPath;
        RemotePath = remotePath;
        TotalBytes = totalBytes;
        IsDirectory = isDirectory;
    }

    public Guid Id { get; } = Guid.NewGuid();

    public SiteProfile Site { get; }

    public TransferDirection Direction { get; }

    /// <summary>For directory jobs: only create the directory at the destination.</summary>
    public bool IsDirectory { get; }

    /// <summary>Remote modification time, when known (used for conflict checks and timestamp preservation).</summary>
    public DateTime? RemoteModifiedUtc { get; init; }

    /// <summary>Overrides the queue's default conflict action for this job.</summary>
    public ConflictAction? ConflictActionOverride { get; set; }

    /// <summary>Optional permissions (octal digits) to apply after an upload.</summary>
    public int? PermissionsAfterUpload { get; init; }

    /// <summary>When set, the local file is deleted after a successful upload (or the remote after a download).</summary>
    public bool MoveAfterTransfer { get; init; }

    [ObservableProperty]
    public partial string LocalPath { get; set; }

    [ObservableProperty]
    public partial string RemotePath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress), nameof(SizeText))]
    public partial long TotalBytes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress), nameof(SizeText))]
    public partial long TransferredBytes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFinished), nameof(IsActive), nameof(StatusText), nameof(Progress))]
    public partial TransferStatus Status { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedText), nameof(EtaText))]
    public partial double BytesPerSecond { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EtaText))]
    public partial TimeSpan? Remaining { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial int Attempts { get; set; }

    [ObservableProperty]
    public partial DateTime? StartedAt { get; set; }

    [ObservableProperty]
    public partial DateTime? FinishedAt { get; set; }

    public string FileName => Direction == TransferDirection.Upload ? Path.GetFileName(LocalPath) : Utilities.RemotePath.GetFileName(RemotePath);

    public string Source => Direction == TransferDirection.Upload ? LocalPath : RemotePath;

    public string Destination => Direction == TransferDirection.Upload ? RemotePath : LocalPath;

    public string DirectionGlyph => Direction == TransferDirection.Upload ? "" : "";

    public string ServerName => Site.Name;

    public double Progress => Status == TransferStatus.Completed ? 100 : TotalBytes > 0 ? Math.Min(100, TransferredBytes * 100.0 / TotalBytes) : 0;

    public bool IsFinished => Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled or TransferStatus.Skipped;

    public bool IsActive => Status is TransferStatus.Connecting or TransferStatus.Transferring or TransferStatus.Finishing;

    public string SizeText => TotalBytes > 0 ? $"{SizeFormatter.Format(TransferredBytes)} / {SizeFormatter.Format(TotalBytes)}" : SizeFormatter.Format(TransferredBytes);

    public string SpeedText => Status == TransferStatus.Transferring ? SizeFormatter.FormatSpeed(BytesPerSecond) : string.Empty;

    public string EtaText => Status == TransferStatus.Transferring ? SizeFormatter.FormatDuration(Remaining) : string.Empty;

    public string StatusText => Status switch
    {
        TransferStatus.Failed => "Failed: " + Error,
        TransferStatus.Skipped => string.IsNullOrEmpty(Error) ? "Skipped" : "Skipped: " + Error,
        _ => Status.ToString(),
    };

    // ---- worker-side state (not bound) ----
    internal CancellationTokenSource? Cancellation { get; set; }

    internal bool RequeueOnCancel { get; set; }
}
