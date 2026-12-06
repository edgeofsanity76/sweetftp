using System.Collections.Concurrent;
using SweetFtp.Core.Models;

namespace SweetFtp.Core.Transfers;

/// <summary>A remote file that was downloaded to a temp folder for editing.</summary>
public sealed record RemoteEditEntry(SiteProfile Site, string RemotePath, string LocalPath);

/// <summary>
/// Supports "View/Edit": remote files are downloaded to a temporary folder and watched; when the user
/// saves the file in their editor, <see cref="FileChanged"/> is raised so the caller can upload it back.
/// </summary>
public sealed class RemoteEditManager : IDisposable
{
    private readonly ConcurrentDictionary<string, FileWatch> _watches = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _debounce;

    public RemoteEditManager(string? tempRoot = null, TimeSpan? debounce = null)
    {
        TempRoot = tempRoot ?? Path.Combine(Path.GetTempPath(), "SweetFTP", "edit");
        _debounce = debounce ?? TimeSpan.FromMilliseconds(700);
    }

    public string TempRoot { get; }

    /// <summary>Raised on a thread-pool thread after an edited file has been saved (debounced).</summary>
    public event EventHandler<RemoteEditEntry>? FileChanged;

    public IReadOnlyList<RemoteEditEntry> Entries => _watches.Values.Select(w => w.Entry).ToList();

    /// <summary>Returns a unique temp path for a remote file.</summary>
    public string CreateLocalPath(SiteProfile site, string remotePath)
    {
        var folder = Path.Combine(TempRoot, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, Utilities.LocalPathHelper.SanitizeFileName(Utilities.RemotePath.GetFileName(remotePath)));
    }

    /// <summary>Starts watching a downloaded file for changes.</summary>
    public RemoteEditEntry Watch(SiteProfile site, string remotePath, string localPath)
    {
        var entry = new RemoteEditEntry(site, remotePath, Path.GetFullPath(localPath));
        StopWatching(entry.LocalPath);
        var watch = new FileWatch(entry, this);
        _watches[entry.LocalPath] = watch;
        return entry;
    }

    public void StopWatching(string localPath)
    {
        if (_watches.TryRemove(Path.GetFullPath(localPath), out var watch))
        {
            watch.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var key in _watches.Keys.ToList())
        {
            StopWatching(key);
        }

        try
        {
            if (Directory.Exists(TempRoot))
            {
                Directory.Delete(TempRoot, recursive: true);
            }
        }
        catch (Exception)
        {
            // Files may still be open in an editor.
        }
    }

    private sealed class FileWatch : IDisposable
    {
        private readonly FileSystemWatcher _watcher;
        private readonly Timer _timer;
        private readonly RemoteEditManager _owner;
        private DateTime _lastWrite;

        public FileWatch(RemoteEditEntry entry, RemoteEditManager owner)
        {
            Entry = entry;
            _owner = owner;
            _lastWrite = File.Exists(entry.LocalPath) ? File.GetLastWriteTimeUtc(entry.LocalPath) : DateTime.MinValue;
            _timer = new Timer(_ => Fire(), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(entry.LocalPath)!, Path.GetFileName(entry.LocalPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                IncludeSubdirectories = false,
            };
            _watcher.Changed += (_, _) => Schedule();
            _watcher.Created += (_, _) => Schedule();
            _watcher.Renamed += (_, _) => Schedule(); // editors that save via temp file + rename
            _watcher.EnableRaisingEvents = true;
        }

        public RemoteEditEntry Entry { get; }

        public void Dispose()
        {
            _watcher.Dispose();
            _timer.Dispose();
        }

        private void Schedule() => _timer.Change(_owner._debounce, Timeout.InfiniteTimeSpan);

        private void Fire()
        {
            if (!File.Exists(Entry.LocalPath))
            {
                return;
            }

            var write = File.GetLastWriteTimeUtc(Entry.LocalPath);
            if (write == _lastWrite)
            {
                return;
            }

            _lastWrite = write;
            _owner.FileChanged?.Invoke(_owner, Entry);
        }
    }
}
