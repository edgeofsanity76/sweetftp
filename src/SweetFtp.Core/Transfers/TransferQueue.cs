using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;
using FluentFTP.Exceptions;
using Renci.SshNet.Common;
using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Utilities;

namespace SweetFtp.Core.Transfers;

/// <summary>
/// A multi-threaded transfer queue. Up to <see cref="TransferOptions.MaxConcurrency"/> jobs run at once,
/// each on its own pooled connection. Supports pause/resume, cancel, automatic retry with resume,
/// conflict resolution, bandwidth limiting and progress reporting.
/// </summary>
/// <remarks>
/// All changes to <see cref="Jobs"/> and to <see cref="TransferJob"/> properties are posted to the
/// <see cref="SynchronizationContext"/> passed to the constructor (the UI thread), so they can be bound directly.
/// </remarks>
public sealed class TransferQueue : IAsyncDisposable
{
    private readonly SynchronizationContext? _context;
    private readonly ConnectionPool _pool;
    private readonly Lock _gate = new();
    private readonly LinkedList<TransferJob> _pending = new();
    private readonly HashSet<TransferJob> _active = [];
    private readonly HashSet<TransferJob> _autoResume = [];
    private readonly HashSet<string> _knownRemoteDirectories = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _conflictGate = new(1, 1);
    private TaskCompletionSource _idle = CreateCompletedIdle();
    private ConflictAction? _stickyConflictAction;
    private TransferOptions _options;
    private bool _paused;
    private bool _disposed;

    public TransferQueue(IRemoteClientFactory factory, TransferOptions? options = null, SynchronizationContext? context = null)
    {
        _pool = new ConnectionPool(factory);
        _pool.Log += (_, e) => RaiseLog(e);
        _context = context;
        _options = options ?? new TransferOptions();
        UploadLimiter = new BandwidthLimiter(_options.UploadLimitBytesPerSecond);
        DownloadLimiter = new BandwidthLimiter(_options.DownloadLimitBytesPerSecond);
    }

    /// <summary>All jobs (queued, active and finished). Mutated on the synchronization context.</summary>
    public ObservableCollection<TransferJob> Jobs { get; } = [];

    public BandwidthLimiter UploadLimiter { get; }

    public BandwidthLimiter DownloadLimiter { get; }

    /// <summary>Asked when a destination file exists and the action is <see cref="ConflictAction.Ask"/>. Calls are serialized.</summary>
    public Func<TransferConflict, Task<ConflictResolution>>? ConflictResolver { get; set; }

    /// <summary>Raised (on the synchronization context) when a job reaches a final state.</summary>
    public event EventHandler<TransferJob>? JobFinished;

    /// <summary>Raised (on the synchronization context) when the queue runs out of work.</summary>
    public event EventHandler? QueueCompleted;

    public event EventHandler<LogEntry>? Log;

    public TransferOptions Options
    {
        get => _options;
        set
        {
            _options = value ?? throw new ArgumentNullException(nameof(value));
            UploadLimiter.LimitBytesPerSecond = value.UploadLimitBytesPerSecond;
            DownloadLimiter.LimitBytesPerSecond = value.DownloadLimitBytesPerSecond;
            Pump();
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _paused;
            }
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _active.Count;
            }
        }
    }

    public bool IsBusy
    {
        get
        {
            lock (_gate)
            {
                return _active.Count > 0 || (_pending.Count > 0 && !_paused);
            }
        }
    }

    public void Enqueue(TransferJob job) => EnqueueRange([job]);

    public void EnqueueRange(IEnumerable<TransferJob> jobs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var list = jobs.ToList();
        if (list.Count == 0)
        {
            return;
        }

        foreach (var job in list)
        {
            job.Status = TransferStatus.Queued;
        }

        // Add to the visible list first so the UI sees jobs before they start.
        Ui(() =>
        {
            foreach (var job in list)
            {
                Jobs.Add(job);
            }
        });

        lock (_gate)
        {
            foreach (var job in list)
            {
                _pending.AddLast(job);
            }
        }

        Pump();
    }

    /// <summary>Stops starting new jobs and interrupts running ones; they will resume where they left off.</summary>
    public void Pause()
    {
        List<TransferJob> running;
        lock (_gate)
        {
            _paused = true;
            running = [.. _active];
            foreach (var job in running)
            {
                job.RequeueOnCancel = true;
            }
        }

        foreach (var job in running)
        {
            TryCancel(job);
        }

        Pump();
    }

    public void Resume()
    {
        lock (_gate)
        {
            _paused = false;
        }

        Pump();
    }

    public void Cancel(TransferJob job)
    {
        bool wasPending;
        lock (_gate)
        {
            wasPending = _pending.Remove(job);
            if (!wasPending && _active.Contains(job))
            {
                job.RequeueOnCancel = false;
            }
        }

        if (wasPending)
        {
            Finish(job, TransferStatus.Cancelled, null);
            Pump();
        }
        else
        {
            TryCancel(job);
        }
    }

    public void CancelAll()
    {
        List<TransferJob> pending;
        List<TransferJob> running;
        lock (_gate)
        {
            pending = [.. _pending];
            _pending.Clear();
            running = [.. _active];
            foreach (var job in running)
            {
                job.RequeueOnCancel = false;
            }
        }

        foreach (var job in pending)
        {
            Finish(job, TransferStatus.Cancelled, null);
        }

        foreach (var job in running)
        {
            TryCancel(job);
        }

        Pump();
    }

    /// <summary>Puts a failed, cancelled or skipped job back in the queue.</summary>
    public void Retry(TransferJob job) => RetryRange([job]);

    public void RetryFailed() => RetryRange(Jobs.Where(j => j.Status is TransferStatus.Failed or TransferStatus.Cancelled).ToList());

    public void RetryRange(IEnumerable<TransferJob> jobs)
    {
        var list = jobs.Where(j => j.IsFinished && j.Status != TransferStatus.Completed).ToList();
        foreach (var job in list)
        {
            job.Status = TransferStatus.Queued;
            job.Error = null;
            job.FinishedAt = null;
        }

        lock (_gate)
        {
            foreach (var job in list)
            {
                _pending.AddLast(job);
            }
        }

        Pump();
    }

    /// <summary>Moves a queued job to the front of the queue.</summary>
    public void Prioritize(TransferJob job)
    {
        lock (_gate)
        {
            if (_pending.Remove(job))
            {
                _pending.AddFirst(job);
            }
        }
    }

    /// <summary>Removes a job from the list, cancelling it if needed.</summary>
    public void Remove(TransferJob job)
    {
        if (!job.IsFinished)
        {
            Cancel(job);
        }

        Ui(() => Jobs.Remove(job));
    }

    public void ClearFinished(bool onlySuccessful = false)
    {
        Ui(() =>
        {
            foreach (var job in Jobs.Where(j => onlySuccessful ? j.Status == TransferStatus.Completed : j.IsFinished).ToList())
            {
                Jobs.Remove(job);
            }
        });
    }

    /// <summary>Forgets "apply to all" conflict decisions.</summary>
    public void ResetConflictDecisions() => _stickyConflictAction = null;

    /// <summary>Completes when nothing is running and nothing runnable is queued.</summary>
    public Task WhenIdleAsync()
    {
        lock (_gate)
        {
            return _idle.Task;
        }
    }

    /// <summary>Drops pooled connections for a site (call after the site's settings change).</summary>
    public Task DrainConnectionsAsync(Guid siteId) => _pool.DrainAsync(siteId);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelAll();
        await Task.WhenAny(WhenIdleAsync(), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        await _pool.DisposeAsync().ConfigureAwait(false);
        _conflictGate.Dispose();
    }

    // ------------------------------------------------------------------ scheduling

    private void Pump()
    {
        var toStart = new List<TransferJob>();
        var becameIdle = false;
        lock (_gate)
        {
            while (!_paused && !_disposed && _active.Count < Math.Max(1, _options.MaxConcurrency) && _pending.First is { } node)
            {
                _pending.RemoveFirst();
                var job = node.Value;
                job.Cancellation?.Dispose();
                job.Cancellation = new CancellationTokenSource();
                job.RequeueOnCancel = false;
                _active.Add(job);
                toStart.Add(job);
            }

            var idle = _active.Count == 0 && (_pending.Count == 0 || _paused || _disposed);
            if (idle && !_idle.Task.IsCompleted)
            {
                becameIdle = true;
            }
            else if (!idle && _idle.Task.IsCompleted)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        foreach (var job in toStart)
        {
            _ = Task.Run(() => RunJobAsync(job));
        }

        if (becameIdle)
        {
            TaskCompletionSource idleSource;
            bool drained;
            lock (_gate)
            {
                idleSource = _idle;
                drained = _pending.Count == 0;
            }

            if (drained)
            {
                _stickyConflictAction = null;
                lock (_knownRemoteDirectories)
                {
                    _knownRemoteDirectories.Clear();
                }

                Ui(() => QueueCompleted?.Invoke(this, EventArgs.Empty));
            }

            idleSource.TrySetResult();
        }
    }

    private async Task RunJobAsync(TransferJob job)
    {
        var token = job.Cancellation!.Token;
        var finalizeRechecked = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var attemptNumber = attempt;
                Ui(() =>
                {
                    job.Attempts = attemptNumber;
                    job.Status = TransferStatus.Connecting;
                    job.Error = null;
                    job.StartedAt ??= DateTime.Now;
                });

                IRemoteClient? client = null;
                var faulted = false;
                var recheck = false;
                try
                {
                    client = await _pool.AcquireAsync(job.Site, token).ConfigureAwait(false);
                    var (status, message) = await ExecuteAsync(client, job, token).ConfigureAwait(false);
                    Finish(job, status, message);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    faulted = true;
                    throw;
                }
                catch (Exception ex)
                {
                    faulted = true;

                    // All data was sent but the server never confirmed it: check the file on a new connection.
                    // This is not a failed transfer, so it doesn't use up a retry and runs straight away.
                    recheck = ex is TransferFinalizeException && !finalizeRechecked;
                    if (recheck)
                    {
                        finalizeRechecked = true;
                        attempt--;
                    }
                    else if (!IsRetryable(ex) || attempt > _options.RetryCount)
                    {
                        Finish(job, TransferStatus.Failed, Describe(ex));
                        return;
                    }

                    RaiseLog(LogEntry.Create(
                        LogLevel.Warning,
                        recheck
                            ? $"{job.FileName}: {Describe(ex)} — checking the file on a new connection"
                            : $"{job.FileName}: {Describe(ex)} — retrying ({attempt}/{_options.RetryCount})",
                        job.Site.Host));
                    Ui(() =>
                    {
                        job.Status = TransferStatus.Queued;
                        job.Error = Describe(ex);
                        job.BytesPerSecond = 0;
                    });
                }
                finally
                {
                    if (client is not null)
                    {
                        await _pool.ReleaseAsync(client, faulted).ConfigureAwait(false);
                    }
                }

                if (!recheck)
                {
                    await Task.Delay(TimeSpan.FromTicks(_options.RetryDelay.Ticks * attempt), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (job.RequeueOnCancel)
            {
                job.RequeueOnCancel = false;
                lock (_gate)
                {
                    _autoResume.Add(job);
                    _pending.AddFirst(job);
                }

                Ui(() =>
                {
                    job.Status = TransferStatus.Queued;
                    job.BytesPerSecond = 0;
                    job.Remaining = null;
                });
            }
            else
            {
                Finish(job, TransferStatus.Cancelled, null);
            }
        }
        catch (Exception ex)
        {
            Finish(job, TransferStatus.Failed, Describe(ex));
        }
        finally
        {
            lock (_gate)
            {
                _active.Remove(job);
            }

            Pump();
        }
    }

    // ------------------------------------------------------------------ transfers

    private async Task<(TransferStatus Status, string? Message)> ExecuteAsync(IRemoteClient client, TransferJob job, CancellationToken token)
    {
        if (job.IsDirectory)
        {
            if (job.Direction == TransferDirection.Upload)
            {
                await EnsureRemoteDirectoryAsync(client, job.RemotePath, token).ConfigureAwait(false);
            }
            else
            {
                Directory.CreateDirectory(job.LocalPath);
            }

            return (TransferStatus.Completed, null);
        }

        return job.Direction == TransferDirection.Download
            ? await DownloadAsync(client, job, token).ConfigureAwait(false)
            : await UploadAsync(client, job, token).ConfigureAwait(false);
    }

    private async Task<(TransferStatus, string?)> DownloadAsync(IRemoteClient client, TransferJob job, CancellationToken token)
    {
        var remote = await client.GetItemAsync(job.RemotePath, token).ConfigureAwait(false)
                     ?? throw new FileNotFoundException($"Remote file not found: {job.RemotePath}");
        if (remote.IsDirectory)
        {
            throw new IOException($"{job.RemotePath} is a directory.");
        }

        var total = remote.Size;
        Ui(() => job.TotalBytes = total);

        var localPath = job.LocalPath;
        long offset = 0;
        var alreadyComplete = false;
        if (File.Exists(localPath))
        {
            var info = new FileInfo(localPath);
            var (action, newName) = await ResolveConflictAsync(new TransferConflict(job, total, remote.ModifiedUtc ?? job.RemoteModifiedUtc, info.Length, info.LastWriteTimeUtc), token).ConfigureAwait(false);
            switch (action)
            {
                case ConflictAction.Skip:
                    return (TransferStatus.Skipped, "File exists");
                case ConflictAction.Resume when info.Length >= total:
                    if (!IsAutoResume(job))
                    {
                        return (TransferStatus.Skipped, "Already complete");
                    }

                    // An earlier attempt already received everything; just finish off.
                    alreadyComplete = true;
                    break;
                case ConflictAction.Resume:
                    offset = info.Length;
                    break;
                case ConflictAction.Rename:
                    var directory = Path.GetDirectoryName(localPath)!;
                    var unique = newName ?? LocalPathHelper.GetUniqueName(Path.GetFileName(localPath), n => File.Exists(Path.Combine(directory, n)));
                    localPath = Path.Combine(directory, unique);
                    var renamed = localPath;
                    Ui(() => job.LocalPath = renamed);
                    break;
            }
        }

        var parent = Path.GetDirectoryName(localPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (!alreadyComplete)
        {
            MarkAutoResume(job);
            await using var destination = new FileStream(localPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, _options.BufferSize, useAsync: true);
            destination.SetLength(offset);
            destination.Seek(offset, SeekOrigin.Begin);
            var source = await client.OpenReadAsync(job.RemotePath, offset, token).ConfigureAwait(false);
            await CopyThenCloseRemoteAsync(source, destination, source, job, offset, total, DownloadLimiter, token).ConfigureAwait(false);
        }
        else
        {
            SetFinishing(job, total);
        }

        if (_options.PreserveTimestamps && (remote.ModifiedUtc ?? job.RemoteModifiedUtc) is { } modified)
        {
            TryRun(() => File.SetLastWriteTimeUtc(localPath, modified));
        }

        if (job.MoveAfterTransfer)
        {
            await client.DeleteFileAsync(job.RemotePath, token).ConfigureAwait(false);
        }

        return (TransferStatus.Completed, null);
    }

    private async Task<(TransferStatus, string?)> UploadAsync(IRemoteClient client, TransferJob job, CancellationToken token)
    {
        var local = new FileInfo(job.LocalPath);
        if (!local.Exists)
        {
            throw new FileNotFoundException($"Local file not found: {job.LocalPath}", job.LocalPath);
        }

        var total = local.Length;
        Ui(() => job.TotalBytes = total);

        var remotePath = job.RemotePath;
        long offset = 0;
        var alreadyComplete = false;
        var existing = await client.GetItemAsync(remotePath, token).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.IsDirectory)
            {
                throw new IOException($"A directory named {remotePath} already exists.");
            }

            var (action, newName) = await ResolveConflictAsync(new TransferConflict(job, total, local.LastWriteTimeUtc, existing.Size, existing.ModifiedUtc), token).ConfigureAwait(false);
            switch (action)
            {
                case ConflictAction.Skip:
                    return (TransferStatus.Skipped, "File exists");
                case ConflictAction.Resume when existing.Size >= total:
                    if (!IsAutoResume(job))
                    {
                        return (TransferStatus.Skipped, "Already complete");
                    }

                    // An earlier attempt already sent everything; verify and finish off.
                    alreadyComplete = true;
                    break;
                case ConflictAction.Resume:
                    offset = existing.Size;
                    break;
                case ConflictAction.Rename:
                    var parentDir = RemotePath.GetParent(remotePath);
                    var names = (await client.ListAsync(parentDir, token).ConfigureAwait(false)).Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
                    remotePath = RemotePath.Combine(parentDir, newName ?? LocalPathHelper.GetUniqueName(RemotePath.GetFileName(remotePath), names.Contains));
                    var renamed = remotePath;
                    Ui(() => job.RemotePath = renamed);
                    break;
            }
        }
        else
        {
            await EnsureRemoteDirectoryAsync(client, RemotePath.GetParent(remotePath), token).ConfigureAwait(false);
        }

        if (!alreadyComplete)
        {
            MarkAutoResume(job);
            await using var source = new FileStream(local.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, _options.BufferSize, useAsync: true);
            source.Seek(offset, SeekOrigin.Begin);
            var destination = await client.OpenWriteAsync(remotePath, append: offset > 0, token).ConfigureAwait(false);
            await CopyThenCloseRemoteAsync(source, destination, destination, job, offset, total, UploadLimiter, token).ConfigureAwait(false);
        }
        else
        {
            SetFinishing(job, total);
        }

        if (_options.VerifyUploadSize)
        {
            var after = await client.GetItemAsync(remotePath, token).ConfigureAwait(false);
            if (after is not null && after.Size != total && after.Size > 0)
            {
                throw new IOException($"Size mismatch after upload (local {total}, remote {after.Size}).");
            }
        }

        if (_options.PreserveTimestamps)
        {
            try
            {
                await client.SetModifiedTimeAsync(remotePath, local.LastWriteTimeUtc, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RaiseLog(LogEntry.Create(LogLevel.Warning, $"Could not set modification time of {remotePath}: {ex.Message}", job.Site.Host));
            }
        }

        if (job.PermissionsAfterUpload is { } permissions && client.SupportsPermissions)
        {
            await client.SetPermissionsAsync(remotePath, permissions, token).ConfigureAwait(false);
        }

        if (job.MoveAfterTransfer)
        {
            TryRun(() => File.Delete(local.FullName));
        }

        return (TransferStatus.Completed, null);
    }

    /// <summary>
    /// Copies the data, then closes the remote stream. Closing an FTP data stream waits for the server's
    /// "transfer complete" reply, which can be lost after a long transfer, so that wait is bounded.
    /// </summary>
    private async Task CopyThenCloseRemoteAsync(Stream source, Stream destination, Stream remote, TransferJob job, long offset, long total, BandwidthLimiter limiter, CancellationToken token)
    {
        try
        {
            await CopyAsync(source, destination, job, offset, total, limiter, token).ConfigureAwait(false);
        }
        catch
        {
            await CloseQuietlyAsync(remote).ConfigureAwait(false);
            throw;
        }

        SetFinishing(job, total);
        var timeout = _options.FinalizeTimeout ?? TimeSpan.FromSeconds(Math.Max(60, job.Site.TimeoutSeconds));

        // Some streams close synchronously even from DisposeAsync, so run it on the pool to keep the timeout effective.
        var close = Task.Run(async () => await remote.DisposeAsync().ConfigureAwait(false), CancellationToken.None);
        try
        {
            await close.WaitAsync(timeout, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Observe(close);
            throw new TransferFinalizeException($"The server did not confirm the end of the transfer within {timeout.TotalSeconds:0} s.");
        }
        catch (OperationCanceledException)
        {
            Observe(close);
            throw;
        }
        catch (Exception ex)
        {
            throw new TransferFinalizeException($"The server did not confirm the end of the transfer ({Describe(ex)}).", ex);
        }
    }

    private static async Task CloseQuietlyAsync(Stream stream)
    {
        var close = Task.Run(async () => await stream.DisposeAsync().ConfigureAwait(false), CancellationToken.None);
        try
        {
            await close.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The transfer already failed; that error is the one to report.
            Observe(close);
        }
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void SetFinishing(TransferJob job, long total) => Ui(() =>
    {
        job.Status = TransferStatus.Finishing;
        job.TransferredBytes = Math.Max(job.TransferredBytes, total);
        job.BytesPerSecond = 0;
        job.Remaining = null;
    });

    private async Task CopyAsync(Stream source, Stream destination, TransferJob job, long offset, long total, BandwidthLimiter limiter, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        try
        {
            var done = offset;
            var meter = new SpeedMeter();
            var clock = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            meter.Sample(done);
            Ui(() =>
            {
                job.Status = TransferStatus.Transferring;
                job.TransferredBytes = offset;
            });

            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, _options.BufferSize), token).ConfigureAwait(false)) > 0)
            {
                await limiter.WaitAsync(read, token).ConfigureAwait(false);
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                done += read;

                if (clock.Elapsed - lastReport >= _options.ProgressInterval)
                {
                    lastReport = clock.Elapsed;
                    var speed = meter.Sample(done);
                    var snapshot = done;
                    var remaining = SpeedMeter.EstimateRemaining(total, snapshot, speed);
                    Ui(() =>
                    {
                        job.TransferredBytes = snapshot;
                        job.BytesPerSecond = speed;
                        job.Remaining = remaining;
                    });
                }
            }

            await destination.FlushAsync(token).ConfigureAwait(false);
            var final = done;
            Ui(() => job.TransferredBytes = final);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task EnsureRemoteDirectoryAsync(IRemoteClient client, string directory, CancellationToken token)
    {
        directory = RemotePath.Normalize(directory);
        if (directory is "/" or ".")
        {
            return;
        }

        var key = client.Site.Id + "|" + directory;
        lock (_knownRemoteDirectories)
        {
            if (_knownRemoteDirectories.Contains(key))
            {
                return;
            }
        }

        await client.CreateDirectoryAsync(directory, token).ConfigureAwait(false);
        lock (_knownRemoteDirectories)
        {
            // Remember the directory and all its parents.
            for (var d = directory; d is not "/" and not "."; d = RemotePath.GetParent(d))
            {
                _knownRemoteDirectories.Add(client.Site.Id + "|" + d);
            }
        }
    }

    private async Task<(ConflictAction Action, string? NewName)> ResolveConflictAsync(TransferConflict conflict, CancellationToken token)
    {
        var job = conflict.Job;
        lock (_gate)
        {
            if (_autoResume.Contains(job))
            {
                // We wrote this partial file ourselves in an earlier attempt.
                return (ConflictAction.Resume, null);
            }
        }

        string? newName = null;
        var action = job.ConflictActionOverride ?? _stickyConflictAction ?? _options.DefaultConflictAction;
        if (action == ConflictAction.Ask)
        {
            if (ConflictResolver is null)
            {
                action = ConflictAction.Skip;
            }
            else
            {
                await _conflictGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_stickyConflictAction is { } sticky)
                    {
                        action = sticky;
                    }
                    else
                    {
                        var resolution = await ConflictResolver(conflict).ConfigureAwait(false);
                        action = resolution.Action == ConflictAction.Ask ? ConflictAction.Skip : resolution.Action;
                        newName = resolution.NewName;
                        if (resolution.ApplyToAll)
                        {
                            _stickyConflictAction = action;
                        }
                    }
                }
                finally
                {
                    _conflictGate.Release();
                }
            }
        }

        var sourceNewer = conflict.SourceModifiedUtc is { } s && conflict.DestinationModifiedUtc is { } d && s - d > DirectoryComparer.DefaultTolerance;
        action = action switch
        {
            ConflictAction.OverwriteIfNewer => sourceNewer ? ConflictAction.Overwrite : ConflictAction.Skip,
            ConflictAction.OverwriteIfDifferent => sourceNewer || conflict.SourceSize != conflict.DestinationSize ? ConflictAction.Overwrite : ConflictAction.Skip,
            _ => action,
        };

        return (action, newName);
    }

    // ------------------------------------------------------------------ helpers

    private bool IsAutoResume(TransferJob job)
    {
        lock (_gate)
        {
            return _autoResume.Contains(job);
        }
    }

    private void MarkAutoResume(TransferJob job)
    {
        lock (_gate)
        {
            _autoResume.Add(job);
        }
    }

    private void Finish(TransferJob job, TransferStatus status, string? message)
    {
        lock (_gate)
        {
            _autoResume.Remove(job);
        }

        RaiseLog(LogEntry.Create(
            status switch
            {
                TransferStatus.Completed => LogLevel.Success,
                TransferStatus.Failed => LogLevel.Error,
                _ => LogLevel.Info,
            },
            $"{(job.Direction == TransferDirection.Upload ? "Upload" : "Download")} {status.ToString().ToLowerInvariant()}: {job.Source}{(message is null ? string.Empty : " — " + message)}",
            job.Site.Host));

        Ui(() =>
        {
            job.Status = status;
            job.Error = message;
            job.FinishedAt = DateTime.Now;
            job.BytesPerSecond = 0;
            job.Remaining = null;
            if (status == TransferStatus.Completed && job.TotalBytes > 0)
            {
                job.TransferredBytes = job.TotalBytes;
            }

            JobFinished?.Invoke(this, job);
        });
    }

    private static void TryCancel(TransferJob job)
    {
        try
        {
            job.Cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal static bool IsRetryable(Exception ex) => ex switch
    {
        RemoteAuthenticationException => false,
        UnauthorizedAccessException => false,
        FileNotFoundException => false,
        DirectoryNotFoundException => false,
        NotSupportedException => false,
        FtpCommandException ftp when ftp.CompletionCode?.StartsWith('5') == true => false,
        SftpPermissionDeniedException => false,
        SftpPathNotFoundException => false,
        _ => true,
    };

    private static string Describe(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message;

    private static void TryRun(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            // Non-critical (timestamps, cleanup).
        }
    }

    private void RaiseLog(LogEntry entry) => Log?.Invoke(this, entry);

    private void Ui(Action action)
    {
        if (_context is null || SynchronizationContext.Current == _context)
        {
            action();
        }
        else
        {
            _context.Post(static state => ((Action)state!)(), action);
        }
    }

    private static TaskCompletionSource CreateCompletedIdle()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }
}
