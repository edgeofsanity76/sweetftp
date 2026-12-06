using SweetFtp.Core.Transfers;

namespace SweetFtp.Core.Storage;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>User preferences, persisted as JSON.</summary>
public sealed class AppSettings
{
    public int MaxConcurrentTransfers { get; set; } = 4;

    public int RetryCount { get; set; } = 3;

    public int RetryDelaySeconds { get; set; } = 3;

    /// <summary>KB/s; 0 = unlimited.</summary>
    public int UploadLimitKBps { get; set; }

    /// <summary>KB/s; 0 = unlimited.</summary>
    public int DownloadLimitKBps { get; set; }

    public ConflictAction DefaultConflictAction { get; set; } = ConflictAction.Ask;

    public bool PreserveTimestamps { get; set; } = true;

    public bool ShowHiddenFiles { get; set; }

    public bool ConfirmDelete { get; set; } = true;

    /// <summary>Files matching these patterns are skipped when transferring folders.</summary>
    public string ExcludePatterns { get; set; } = "Thumbs.db; desktop.ini; .DS_Store";

    public AppTheme Theme { get; set; } = AppTheme.System;

    public string? LastLocalDirectory { get; set; }

    public List<string> QuickConnectHistory { get; set; } = [];

    /// <summary>Double-clicking a file transfers it (true) or opens it for viewing/editing (false).</summary>
    public bool DoubleClickTransfers { get; set; } = true;

    public int KeepAliveSeconds { get; set; } = 60;

    public TransferOptions ToTransferOptions() => new()
    {
        MaxConcurrency = Math.Clamp(MaxConcurrentTransfers, 1, 32),
        RetryCount = Math.Clamp(RetryCount, 0, 20),
        RetryDelay = TimeSpan.FromSeconds(Math.Clamp(RetryDelaySeconds, 0, 120)),
        DefaultConflictAction = DefaultConflictAction,
        PreserveTimestamps = PreserveTimestamps,
        UploadLimitBytesPerSecond = Math.Max(0, UploadLimitKBps) * 1024L,
        DownloadLimitBytesPerSecond = Math.Max(0, DownloadLimitKBps) * 1024L,
    };

    public void AddQuickConnect(string address)
    {
        QuickConnectHistory.RemoveAll(a => string.Equals(a, address, StringComparison.OrdinalIgnoreCase));
        QuickConnectHistory.Insert(0, address);
        if (QuickConnectHistory.Count > 15)
        {
            QuickConnectHistory.RemoveRange(15, QuickConnectHistory.Count - 15);
        }
    }

    public static string DefaultPath => Path.Combine(JsonFile.AppDataDirectory, "settings.json");

    public static async Task<AppSettings> LoadAsync(string? path = null)
    {
        try
        {
            return await JsonFile.ReadAsync<AppSettings>(path ?? DefaultPath).ConfigureAwait(false) ?? new AppSettings();
        }
        catch (Exception)
        {
            return new AppSettings();
        }
    }

    public Task SaveAsync(string? path = null) => JsonFile.WriteAsync(path ?? DefaultPath, this);
}
