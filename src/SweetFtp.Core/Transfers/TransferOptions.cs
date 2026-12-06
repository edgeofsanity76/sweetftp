namespace SweetFtp.Core.Transfers;

public sealed record TransferOptions
{
    public int MaxConcurrency { get; init; } = 4;

    public int RetryCount { get; init; } = 3;

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);

    public ConflictAction DefaultConflictAction { get; init; } = ConflictAction.Ask;

    public bool PreserveTimestamps { get; init; } = true;

    /// <summary>After an upload, check that the remote size matches the local size.</summary>
    public bool VerifyUploadSize { get; init; } = true;

    public long UploadLimitBytesPerSecond { get; init; }

    public long DownloadLimitBytesPerSecond { get; init; }

    public int BufferSize { get; init; } = 128 * 1024;

    /// <summary>
    /// How long to wait for the server to confirm a transfer once all data has been sent (the FTP "226" reply).
    /// After a long transfer a router may have silently dropped the idle control connection, so the reply never comes.
    /// When this expires, the file is checked on a fresh connection instead. Null means the site timeout, at least 60 s.
    /// </summary>
    public TimeSpan? FinalizeTimeout { get; init; }

    /// <summary>Minimum interval between progress notifications per job.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(150);
}

/// <summary>Describes an existing destination file, passed to the conflict resolver.</summary>
public sealed record TransferConflict(
    TransferJob Job,
    long SourceSize,
    DateTime? SourceModifiedUtc,
    long DestinationSize,
    DateTime? DestinationModifiedUtc);

/// <summary>The user's answer to a <see cref="TransferConflict"/>.</summary>
public sealed record ConflictResolution(ConflictAction Action, bool ApplyToAll = false, string? NewName = null);
