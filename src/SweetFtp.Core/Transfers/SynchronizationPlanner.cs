using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Utilities;

namespace SweetFtp.Core.Transfers;

public enum SyncDirection
{
    /// <summary>Make the remote directory match the local one.</summary>
    LocalToRemote,
    /// <summary>Make the local directory match the remote one.</summary>
    RemoteToLocal,
}

public sealed record SyncOptions
{
    /// <summary>Delete destination files that do not exist at the source (mirror mode).</summary>
    public bool DeleteExtraneous { get; init; }

    public bool CompareTimestamps { get; init; } = true;

    /// <summary>When false, destination files that are newer than the source are left alone.</summary>
    public bool OverwriteNewer { get; init; }

    public FileFilter Exclude { get; init; } = FileFilter.Empty;
}

/// <summary>The work needed to synchronize two directories.</summary>
public sealed record SyncPlan(IReadOnlyList<TransferJob> Transfers, IReadOnlyList<RemoteItem> RemoteDeletions, IReadOnlyList<string> LocalDeletions)
{
    public bool IsEmpty => Transfers.Count == 0 && RemoteDeletions.Count == 0 && LocalDeletions.Count == 0;
}

/// <summary>Compares a local and a remote tree and plans the transfers to synchronize them.</summary>
public static class SynchronizationPlanner
{
    public static async Task<SyncPlan> PlanAsync(
        IRemoteClient client,
        string localDirectory,
        string remoteDirectory,
        SyncDirection direction,
        SyncOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SyncOptions();
        var transfers = new List<TransferJob>();
        var remoteDeletes = new List<RemoteItem>();
        var localDeletes = new List<string>();
        await WalkAsync(client, localDirectory, remoteDirectory, direction, options, transfers, remoteDeletes, localDeletes, 0, cancellationToken).ConfigureAwait(false);
        return new SyncPlan(transfers, remoteDeletes, localDeletes);
    }

    private static async Task WalkAsync(
        IRemoteClient client,
        string localDirectory,
        string remoteDirectory,
        SyncDirection direction,
        SyncOptions options,
        List<TransferJob> transfers,
        List<RemoteItem> remoteDeletes,
        List<string> localDeletes,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth > 64)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var local = Directory.Exists(localDirectory)
            ? new DirectoryInfo(localDirectory).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System })
                .Where(i => !options.Exclude.IsMatch(i.Name))
                .Select(LocalItem.From)
                .ToList()
            : [];
        var remote = (await client.ListAsync(remoteDirectory, cancellationToken).ConfigureAwait(false))
            .Where(r => !r.IsDotEntry && !options.Exclude.IsMatch(r.Name))
            .ToList();

        var comparison = DirectoryComparer.Compare(local, remote, options.CompareTimestamps);
        var localByName = local.ToDictionary(l => l.Name, StringComparer.OrdinalIgnoreCase);
        var remoteByName = remote.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        if (direction == SyncDirection.LocalToRemote)
        {
            foreach (var (name, status) in comparison.Local)
            {
                var l = localByName[name];
                var remotePath = RemotePath.Combine(remoteDirectory, l.Name);
                switch (status)
                {
                    case CompareStatus.OnlyLocal:
                        transfers.AddRange(TransferPlanner.PlanUpload(client.Site, [l.FullPath], remoteDirectory, options.Exclude));
                        break;
                    case CompareStatus.Same when l.IsDirectory:
                        await WalkAsync(client, l.FullPath, remotePath, direction, options, transfers, remoteDeletes, localDeletes, depth + 1, cancellationToken).ConfigureAwait(false);
                        break;
                    case CompareStatus.LocalNewer:
                    case CompareStatus.SizeDiffers:
                    case CompareStatus.RemoteNewer when options.OverwriteNewer:
                        transfers.Add(new TransferJob(client.Site, TransferDirection.Upload, l.FullPath, remotePath, l.Size) { ConflictActionOverride = ConflictAction.Overwrite });
                        break;
                }
            }

            if (options.DeleteExtraneous)
            {
                remoteDeletes.AddRange(comparison.Remote.Where(kv => kv.Value == CompareStatus.OnlyRemote).Select(kv => remoteByName[kv.Key]));
            }
        }
        else
        {
            foreach (var (name, status) in comparison.Remote)
            {
                var r = remoteByName[name];
                var localPath = Path.Combine(localDirectory, LocalPathHelper.SanitizeFileName(r.Name));
                switch (status)
                {
                    case CompareStatus.OnlyRemote:
                        transfers.AddRange(await TransferPlanner.PlanDownloadAsync(client, [r], localDirectory, options.Exclude, cancellationToken).ConfigureAwait(false));
                        break;
                    case CompareStatus.Same when r.IsDirectory:
                        await WalkAsync(client, localPath, r.FullPath, direction, options, transfers, remoteDeletes, localDeletes, depth + 1, cancellationToken).ConfigureAwait(false);
                        break;
                    case CompareStatus.RemoteNewer:
                    case CompareStatus.SizeDiffers:
                    case CompareStatus.LocalNewer when options.OverwriteNewer:
                        transfers.Add(new TransferJob(client.Site, TransferDirection.Download, localPath, r.FullPath, r.Size)
                        {
                            RemoteModifiedUtc = r.ModifiedUtc,
                            ConflictActionOverride = ConflictAction.Overwrite,
                        });
                        break;
                }
            }

            if (options.DeleteExtraneous)
            {
                localDeletes.AddRange(comparison.Local.Where(kv => kv.Value == CompareStatus.OnlyLocal).Select(kv => localByName[kv.Key].FullPath));
            }
        }
    }
}
