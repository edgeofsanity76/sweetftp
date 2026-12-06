using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Utilities;

namespace SweetFtp.Core.Transfers;

/// <summary>Expands files and folders into individual <see cref="TransferJob"/>s.</summary>
public static class TransferPlanner
{
    private const int MaxDepth = 64;

    /// <summary>Plans uploading local files/folders into <paramref name="remoteDirectory"/>.</summary>
    public static IReadOnlyList<TransferJob> PlanUpload(SiteProfile site, IEnumerable<string> localPaths, string remoteDirectory, FileFilter? exclude = null)
    {
        exclude ??= FileFilter.Empty;
        var jobs = new List<TransferJob>();
        foreach (var path in localPaths)
        {
            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (exclude.IsMatch(name))
            {
                continue;
            }

            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                jobs.Add(new TransferJob(site, TransferDirection.Upload, info.FullName, RemotePath.Combine(remoteDirectory, name), info.Length));
            }
            else if (Directory.Exists(path))
            {
                AddLocalDirectory(site, new DirectoryInfo(path), RemotePath.Combine(remoteDirectory, name), exclude, jobs, 0);
            }
        }

        return jobs;
    }

    private static void AddLocalDirectory(SiteProfile site, DirectoryInfo directory, string remoteDirectory, FileFilter exclude, List<TransferJob> jobs, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        var any = false;
        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = directory.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System }).ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (exclude.IsMatch(entry.Name))
            {
                continue;
            }

            any = true;
            if (entry is FileInfo file)
            {
                jobs.Add(new TransferJob(site, TransferDirection.Upload, file.FullName, RemotePath.Combine(remoteDirectory, file.Name), file.Length));
            }
            else if (entry is DirectoryInfo sub && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                AddLocalDirectory(site, sub, RemotePath.Combine(remoteDirectory, sub.Name), exclude, jobs, depth + 1);
            }
        }

        if (!any)
        {
            // Empty directory: create it explicitly (files create their parents automatically).
            jobs.Add(new TransferJob(site, TransferDirection.Upload, directory.FullName, remoteDirectory, 0, isDirectory: true));
        }
    }

    /// <summary>Plans downloading remote files/folders into <paramref name="localDirectory"/>, listing folders recursively.</summary>
    public static async Task<IReadOnlyList<TransferJob>> PlanDownloadAsync(
        IRemoteClient client,
        IEnumerable<RemoteItem> items,
        string localDirectory,
        FileFilter? exclude = null,
        CancellationToken cancellationToken = default)
    {
        exclude ??= FileFilter.Empty;
        var jobs = new List<TransferJob>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item.IsDotEntry || exclude.IsMatch(item.Name))
            {
                continue;
            }

            var localPath = Path.Combine(localDirectory, LocalPathHelper.SanitizeFileName(item.Name));
            if (item.IsDirectory)
            {
                await AddRemoteDirectoryAsync(client, item.FullPath, localPath, exclude, jobs, visited, 0, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                jobs.Add(CreateDownload(client.Site, item, localPath));
            }
        }

        return jobs;
    }

    private static async Task AddRemoteDirectoryAsync(
        IRemoteClient client,
        string remoteDirectory,
        string localDirectory,
        FileFilter exclude,
        List<TransferJob> jobs,
        HashSet<string> visited,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth > MaxDepth || !visited.Add(RemotePath.Normalize(remoteDirectory)))
        {
            return;
        }

        var children = await client.ListAsync(remoteDirectory, cancellationToken).ConfigureAwait(false);
        var any = false;
        foreach (var child in children)
        {
            if (child.IsDotEntry || exclude.IsMatch(child.Name))
            {
                continue;
            }

            any = true;
            var localPath = Path.Combine(localDirectory, LocalPathHelper.SanitizeFileName(child.Name));
            if (child.IsDirectory)
            {
                await AddRemoteDirectoryAsync(client, child.FullPath, localPath, exclude, jobs, visited, depth + 1, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                jobs.Add(CreateDownload(client.Site, child, localPath));
            }
        }

        if (!any)
        {
            jobs.Add(new TransferJob(client.Site, TransferDirection.Download, localDirectory, remoteDirectory, 0, isDirectory: true));
        }
    }

    private static TransferJob CreateDownload(SiteProfile site, RemoteItem item, string localPath) =>
        new(site, TransferDirection.Download, localPath, item.FullPath, item.Size) { RemoteModifiedUtc = item.ModifiedUtc };
}
