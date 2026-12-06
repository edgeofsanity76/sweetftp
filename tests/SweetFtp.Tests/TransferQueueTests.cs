using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Transfers;
using SweetFtp.Core.Utilities;
using SweetFtp.Tests.Fakes;

namespace SweetFtp.Tests;

public class TransferQueueTests
{
    private static readonly SiteProfile Site = new() { Name = "fake", Host = "fake.local" };

    private static TransferQueue CreateQueue(FakeServer server, TransferOptions? options = null) =>
        new(new FakeClientFactory(server), options ?? new TransferOptions { RetryDelay = TimeSpan.FromMilliseconds(10) });

    private static async Task RunAsync(TransferQueue queue)
    {
        var timeout = Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var finished = await Task.WhenAny(queue.WhenIdleAsync(), timeout);
        Assert.NotSame(timeout, finished);
    }

    [Fact]
    public async Task Upload_TransfersFileAndCreatesParents()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(300_000);
        var local = temp.WriteFile("a.bin", content);
        var server = new FakeServer();
        await using var queue = CreateQueue(server);

        var job = new TransferJob(Site, TransferDirection.Upload, local, "/deep/path/a.bin", content.Length);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Completed, job.Status);
        Assert.Equal(content, server.Files["/deep/path/a.bin"]);
        Assert.True(server.Directories.ContainsKey("/deep/path"));
        Assert.Equal(100, job.Progress);
    }

    [Fact]
    public async Task Upload_PreservesTimestampAndAppliesPermissions()
    {
        using var temp = new TempDirectory();
        var local = temp.WriteFile("t.txt", [1, 2, 3]);
        var stamp = new DateTime(2020, 5, 5, 10, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(local, stamp);
        var server = new FakeServer();
        await using var queue = CreateQueue(server);

        queue.Enqueue(new TransferJob(Site, TransferDirection.Upload, local, "/t.txt", 3) { PermissionsAfterUpload = 640 });
        await RunAsync(queue);

        Assert.Equal(stamp, server.Modified["/t.txt"]);
        Assert.Equal(640, server.PermissionsSet["/t.txt"]);
    }

    [Fact]
    public async Task Download_TransfersFileAndPreservesTimestamp()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(200_000);
        var stamp = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var server = new FakeServer();
        server.AddFile("/remote/file.dat", content, stamp);
        await using var queue = CreateQueue(server);

        var localPath = temp.Combine("sub", "file.dat");
        var job = new TransferJob(Site, TransferDirection.Download, localPath, "/remote/file.dat", content.Length);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Completed, job.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(localPath, TestContext.Current.CancellationToken));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(localPath));
    }

    [Fact]
    public async Task Upload_ServerNeverConfirmsEnd_VerifiesOnNewConnectionAndCompletes()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(300_000);
        var local = temp.WriteFile("big.bin", content);
        var stamp = new DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(local, stamp);
        var server = new FakeServer { HangOnCloseCount = 1 };
        try
        {
            // RetryCount 0: the re-check must not count as a retry.
            await using var queue = CreateQueue(server, new TransferOptions { RetryCount = 0, FinalizeTimeout = TimeSpan.FromMilliseconds(200) });
            var sawFinishing = false;
            var job = new TransferJob(Site, TransferDirection.Upload, local, "/big.bin", content.Length);
            job.PropertyChanged += (_, e) => sawFinishing |= e.PropertyName == nameof(TransferJob.Status) && job.Status == TransferStatus.Finishing;
            queue.Enqueue(job);
            await RunAsync(queue);

            Assert.Equal(TransferStatus.Completed, job.Status);
            Assert.True(sawFinishing);
            Assert.Equal(content, server.Files["/big.bin"]);
            Assert.Equal(stamp, server.Modified["/big.bin"]);
            Assert.Equal(2, server.ConnectCount);
        }
        finally
        {
            server.HungCloseRelease.Set();
        }
    }

    [Fact]
    public async Task Download_ServerNeverConfirmsEnd_CompletesWithoutRetransfer()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(200_000);
        var stamp = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var server = new FakeServer { HangOnCloseCount = 1 };
        server.AddFile("/big.dat", content, stamp);
        try
        {
            await using var queue = CreateQueue(server, new TransferOptions { RetryCount = 0, FinalizeTimeout = TimeSpan.FromMilliseconds(200) });
            var localPath = temp.Combine("big.dat");
            var job = new TransferJob(Site, TransferDirection.Download, localPath, "/big.dat", content.Length);
            queue.Enqueue(job);
            await RunAsync(queue);

            Assert.Equal(TransferStatus.Completed, job.Status);
            Assert.Equal(content, await File.ReadAllBytesAsync(localPath, TestContext.Current.CancellationToken));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(localPath));
        }
        finally
        {
            server.HungCloseRelease.Set();
        }
    }

    [Fact]
    public async Task Download_MissingRemoteFile_FailsWithoutRetry()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        await using var queue = CreateQueue(server);
        var job = new TransferJob(Site, TransferDirection.Download, temp.Combine("x"), "/nope", 0);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Failed, job.Status);
        Assert.Equal(1, job.Attempts);
        Assert.Contains("not found", job.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RespectsMaxConcurrency()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer { ChunkDelay = TimeSpan.FromMilliseconds(20) };
        await using var queue = CreateQueue(server, new TransferOptions { MaxConcurrency = 3 });

        var jobs = Enumerable.Range(0, 10)
            .Select(i => new TransferJob(Site, TransferDirection.Upload, temp.WriteFile($"f{i}.bin", TestData.Bytes(200_000, i)), $"/f{i}.bin", 200_000))
            .ToList();
        queue.EnqueueRange(jobs);
        await RunAsync(queue);

        Assert.All(jobs, j => Assert.Equal(TransferStatus.Completed, j.Status));
        Assert.True(server.MaxConcurrentStreams > 1, "transfers should run in parallel");
        Assert.True(server.MaxConcurrentStreams <= 3, $"max {server.MaxConcurrentStreams} streams");
        Assert.True(server.ConnectCount <= 3, "connections should be pooled and reused");
    }

    [Fact]
    public async Task TransientFailure_IsRetriedAndResumed()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(1_000_000);
        var server = new FakeServer();
        server.AddFile("/big.bin", content);
        server.FailNextTransfers = 1;
        await using var queue = CreateQueue(server);

        var localPath = temp.Combine("big.bin");
        var job = new TransferJob(Site, TransferDirection.Download, localPath, "/big.bin", content.Length);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Completed, job.Status);
        Assert.Equal(2, job.Attempts);
        Assert.Equal(content, await File.ReadAllBytesAsync(localPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UploadFailure_ResumesFromPartialRemoteFile()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(1_000_000);
        var local = temp.WriteFile("up.bin", content);
        var server = new FakeServer { FailNextTransfers = 1 };
        await using var queue = CreateQueue(server);

        var job = new TransferJob(Site, TransferDirection.Upload, local, "/up.bin", content.Length);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Completed, job.Status);
        Assert.Equal(2, job.Attempts);
        Assert.Equal(content, server.Files["/up.bin"]);
    }

    [Fact]
    public async Task PermanentFailure_StopsAfterRetryLimit()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer { FailAtStart = true };
        server.AddFile("/f.bin", TestData.Bytes(100_000));
        await using var queue = CreateQueue(server, new TransferOptions { RetryCount = 2, RetryDelay = TimeSpan.FromMilliseconds(1) });

        var job = new TransferJob(Site, TransferDirection.Download, temp.Combine("f.bin"), "/f.bin", 100_000);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Failed, job.Status);
        Assert.Equal(3, job.Attempts);
    }

    [Fact]
    public async Task AuthenticationFailure_IsNotRetried()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer { RejectLogin = true };
        await using var queue = CreateQueue(server);
        var job = new TransferJob(Site, TransferDirection.Upload, temp.WriteFile("a", [1]), "/a", 1);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Failed, job.Status);
        Assert.Equal(1, job.Attempts);
    }

    [Theory]
    [InlineData(ConflictAction.Skip, TransferStatus.Skipped, "old")]
    [InlineData(ConflictAction.Overwrite, TransferStatus.Completed, "new")]
    public async Task Conflict_DefaultAction(ConflictAction action, TransferStatus expectedStatus, string expectedContent)
    {
        using var temp = new TempDirectory();
        var local = temp.WriteFile("c.txt", "new"u8.ToArray());
        var server = new FakeServer();
        server.AddFile("/c.txt", "old"u8.ToArray());
        await using var queue = CreateQueue(server, new TransferOptions { DefaultConflictAction = action });

        var job = new TransferJob(Site, TransferDirection.Upload, local, "/c.txt", 3);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(expectedStatus, job.Status);
        Assert.Equal(expectedContent, System.Text.Encoding.UTF8.GetString(server.Files["/c.txt"]));
    }

    [Fact]
    public async Task Conflict_RenameKeepsBoth()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        server.AddFile("/dl/r.txt", "remote"u8.ToArray());
        var existing = temp.WriteFile("r.txt", "local"u8.ToArray());
        await using var queue = CreateQueue(server, new TransferOptions { DefaultConflictAction = ConflictAction.Rename });

        var job = new TransferJob(Site, TransferDirection.Download, existing, "/dl/r.txt", 6);
        queue.Enqueue(job);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Completed, job.Status);
        Assert.Equal("local", await File.ReadAllTextAsync(existing, TestContext.Current.CancellationToken));
        Assert.Equal("remote", await File.ReadAllTextAsync(temp.Combine("r (1).txt"), TestContext.Current.CancellationToken));
        Assert.EndsWith("r (1).txt", job.LocalPath);
    }

    [Fact]
    public async Task Conflict_OverwriteIfNewer()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        server.AddFile("/newer.txt", "server"u8.ToArray(), DateTime.UtcNow.AddDays(1));
        server.AddFile("/older.txt", "server"u8.ToArray(), DateTime.UtcNow.AddDays(-1));
        var a = temp.WriteFile("newer.txt", "local!"u8.ToArray());
        var b = temp.WriteFile("older.txt", "local!"u8.ToArray());
        await using var queue = CreateQueue(server, new TransferOptions { DefaultConflictAction = ConflictAction.OverwriteIfNewer });

        var jobA = new TransferJob(Site, TransferDirection.Upload, a, "/newer.txt", 6);
        var jobB = new TransferJob(Site, TransferDirection.Upload, b, "/older.txt", 6);
        queue.EnqueueRange([jobA, jobB]);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Skipped, jobA.Status); // server copy is newer
        Assert.Equal(TransferStatus.Completed, jobB.Status);
    }

    [Fact]
    public async Task Conflict_AskWithApplyToAll_AsksOnce()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        var jobs = new List<TransferJob>();
        for (var i = 0; i < 5; i++)
        {
            server.AddFile($"/f{i}.txt", "old"u8.ToArray());
            jobs.Add(new TransferJob(Site, TransferDirection.Upload, temp.WriteFile($"f{i}.txt", "new"u8.ToArray()), $"/f{i}.txt", 3));
        }

        await using var queue = CreateQueue(server, new TransferOptions { DefaultConflictAction = ConflictAction.Ask, MaxConcurrency = 3 });
        var asked = 0;
        queue.ConflictResolver = async conflict =>
        {
            Interlocked.Increment(ref asked);
            await Task.Delay(20);
            return new ConflictResolution(ConflictAction.Overwrite, ApplyToAll: true);
        };

        queue.EnqueueRange(jobs);
        await RunAsync(queue);

        Assert.Equal(1, asked);
        Assert.All(jobs, j => Assert.Equal(TransferStatus.Completed, j.Status));
    }

    [Fact]
    public async Task Cancel_PendingAndActive()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer { ChunkDelay = TimeSpan.FromMilliseconds(50) };
        await using var queue = CreateQueue(server, new TransferOptions { MaxConcurrency = 1 });
        var first = new TransferJob(Site, TransferDirection.Upload, temp.WriteFile("1", TestData.Bytes(2_000_000)), "/1", 2_000_000);
        var second = new TransferJob(Site, TransferDirection.Upload, temp.WriteFile("2", TestData.Bytes(10)), "/2", 10);
        queue.EnqueueRange([first, second]);

        queue.Cancel(second);
        await WaitUntilAsync(() => first.Status == TransferStatus.Transferring);
        queue.Cancel(first);
        await RunAsync(queue);

        Assert.Equal(TransferStatus.Cancelled, first.Status);
        Assert.Equal(TransferStatus.Cancelled, second.Status);
        Assert.False(server.Files.ContainsKey("/2"));
    }

    [Fact]
    public async Task PauseAndResume_ContinuesTransfer()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(1_500_000);
        var server = new FakeServer { ChunkDelay = TimeSpan.FromMilliseconds(15) };
        server.AddFile("/p.bin", content);
        await using var queue = CreateQueue(server);
        var localPath = temp.Combine("p.bin");
        var job = new TransferJob(Site, TransferDirection.Download, localPath, "/p.bin", content.Length);
        queue.Enqueue(job);

        await WaitUntilAsync(() => job.TransferredBytes > 0);
        queue.Pause();
        await RunAsync(queue);
        Assert.True(queue.IsPaused);
        Assert.Equal(TransferStatus.Queued, job.Status);
        Assert.Equal(1, queue.PendingCount);

        queue.Resume();
        await WaitUntilAsync(() => job.IsFinished);
        Assert.Equal(TransferStatus.Completed, job.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(localPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RetryFailed_RequeuesJobs()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        await using var queue = CreateQueue(server, new TransferOptions { RetryCount = 0 });
        var job = new TransferJob(Site, TransferDirection.Download, temp.Combine("late.txt"), "/late.txt", 0);
        queue.Enqueue(job);
        await RunAsync(queue);
        Assert.Equal(TransferStatus.Failed, job.Status);

        server.AddFile("/late.txt", "here now"u8.ToArray());
        queue.RetryFailed();
        await RunAsync(queue);
        Assert.Equal(TransferStatus.Completed, job.Status);
    }

    [Fact]
    public async Task ClearFinished_RemovesOnlyFinishedJobs()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        await using var queue = CreateQueue(server);
        queue.Pause();
        var done = new TransferJob(Site, TransferDirection.Upload, temp.WriteFile("a", [1]), "/a", 1);
        queue.Enqueue(done);
        queue.Resume();
        await RunAsync(queue);

        queue.Pause();
        var waiting = new TransferJob(Site, TransferDirection.Upload, temp.WriteFile("b", [1]), "/b", 1);
        queue.Enqueue(waiting);
        queue.ClearFinished();

        Assert.Equal([waiting], queue.Jobs);
    }

    [Fact]
    public async Task QueueCompleted_IsRaised()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        await using var queue = CreateQueue(server);
        var completed = new TaskCompletionSource();
        queue.QueueCompleted += (_, _) => completed.TrySetResult();
        queue.Enqueue(new TransferJob(Site, TransferDirection.Upload, temp.WriteFile("a", [1]), "/a", 1));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DirectoryJobs_CreateDirectories()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        await using var queue = CreateQueue(server);
        queue.EnqueueRange([
            new TransferJob(Site, TransferDirection.Upload, temp.Path, "/empty/dir", 0, isDirectory: true),
            new TransferJob(Site, TransferDirection.Download, temp.Combine("local-empty"), "/whatever", 0, isDirectory: true),
        ]);
        await RunAsync(queue);

        Assert.True(server.Directories.ContainsKey("/empty/dir"));
        Assert.True(Directory.Exists(temp.Combine("local-empty")));
    }

    [Fact]
    public async Task BandwidthLimit_SlowsTransfer()
    {
        using var temp = new TempDirectory();
        var content = TestData.Bytes(300_000);
        var local = temp.WriteFile("slow.bin", content);
        var server = new FakeServer();
        await using var queue = CreateQueue(server, new TransferOptions { UploadLimitBytesPerSecond = 300_000, BufferSize = 32 * 1024 });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        queue.Enqueue(new TransferJob(Site, TransferDirection.Upload, local, "/slow.bin", content.Length));
        await RunAsync(queue);

        Assert.True(sw.Elapsed > TimeSpan.FromMilliseconds(600), $"took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(content, server.Files["/slow.bin"]);
    }

    [Fact]
    public void IsRetryable_ClassifiesErrors()
    {
        Assert.False(TransferQueue.IsRetryable(new RemoteAuthenticationException("x")));
        Assert.False(TransferQueue.IsRetryable(new FileNotFoundException()));
        Assert.True(TransferQueue.IsRetryable(new IOException("reset")));
        Assert.True(TransferQueue.IsRetryable(new TimeoutException()));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met in time");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}

public class TransferPlannerTests
{
    private static readonly SiteProfile Site = new() { Name = "fake", Host = "fake.local" };

    [Fact]
    public void PlanUpload_ExpandsFoldersRecursively()
    {
        using var temp = new TempDirectory();
        temp.WriteFile(Path.Combine("proj", "index.html"), [1]);
        temp.WriteFile(Path.Combine("proj", "css", "site.css"), [1, 2]);
        temp.WriteFile(Path.Combine("proj", "Thumbs.db"), [1]);
        Directory.CreateDirectory(temp.Combine("proj", "empty"));
        var single = temp.WriteFile("readme.md", [1, 2, 3]);

        var jobs = TransferPlanner.PlanUpload(Site, [temp.Combine("proj"), single], "/www", new FileFilter("Thumbs.db"));

        var map = jobs.ToDictionary(j => j.RemotePath);
        Assert.Equal(4, jobs.Count);
        Assert.Contains("/www/proj/index.html", map.Keys);
        Assert.Contains("/www/proj/css/site.css", map.Keys);
        Assert.Contains("/www/readme.md", map.Keys);
        Assert.True(map["/www/proj/empty"].IsDirectory);
        Assert.Equal(2, map["/www/proj/css/site.css"].TotalBytes);
        Assert.DoesNotContain(jobs, j => j.RemotePath.EndsWith("Thumbs.db", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanDownload_ListsRemoteFoldersRecursively()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        server.AddFile("/site/a.txt", [1]);
        server.AddFile("/site/sub/b.txt", [1, 2]);
        server.AddFile("/site/sub/deeper/c:bad.txt", [1, 2, 3]);
        server.Directories["/site/emptydir"] = 0;
        var client = new FakeRemoteClient(Site, server);
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        var root = new RemoteItem("site", "/site", RemoteItemType.Directory, 0, null);
        var jobs = await TransferPlanner.PlanDownloadAsync(client, [root], temp.Path, cancellationToken: TestContext.Current.CancellationToken);

        var locals = jobs.Select(j => Path.GetRelativePath(temp.Path, j.LocalPath)).ToHashSet();
        Assert.Contains(Path.Combine("site", "a.txt"), locals);
        Assert.Contains(Path.Combine("site", "sub", "b.txt"), locals);
        Assert.Contains(Path.Combine("site", "sub", "deeper", "c_bad.txt"), locals);
        Assert.Contains(jobs, j => j.IsDirectory && j.LocalPath.EndsWith("emptydir", StringComparison.Ordinal));
        Assert.All(jobs, j => Assert.Equal(TransferDirection.Download, j.Direction));
    }
}

public class SynchronizationPlannerTests
{
    private static readonly SiteProfile Site = new() { Name = "fake", Host = "fake.local" };

    [Fact]
    public async Task LocalToRemote_UploadsNewAndChangedFiles()
    {
        using var temp = new TempDirectory();
        var old = DateTime.UtcNow.AddDays(-2);
        var server = new FakeServer();
        server.AddFile("/www/same.txt", [1, 2, 3], DateTime.UtcNow);
        server.AddFile("/www/changed.txt", [1], old);
        server.AddFile("/www/extra.txt", [1]);
        server.AddFile("/www/sub/nested.txt", [9], old);

        var same = temp.WriteFile("same.txt", [1, 2, 3]);
        File.SetLastWriteTimeUtc(same, server.Modified["/www/same.txt"]);
        temp.WriteFile("changed.txt", [1, 2]);
        temp.WriteFile("new.txt", [5]);
        temp.WriteFile(Path.Combine("sub", "nested.txt"), [9, 9]);

        var client = new FakeRemoteClient(Site, server);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var plan = await SynchronizationPlanner.PlanAsync(client, temp.Path, "/www", SyncDirection.LocalToRemote, new SyncOptions { DeleteExtraneous = true }, TestContext.Current.CancellationToken);

        var targets = plan.Transfers.Select(t => t.RemotePath).Order().ToList();
        Assert.Equal(["/www/changed.txt", "/www/new.txt", "/www/sub/nested.txt"], targets);
        Assert.Equal("/www/extra.txt", Assert.Single(plan.RemoteDeletions).FullPath);
        Assert.Empty(plan.LocalDeletions);
    }

    [Fact]
    public async Task RemoteToLocal_DownloadsMissingFiles()
    {
        using var temp = new TempDirectory();
        var server = new FakeServer();
        server.AddFile("/data/a.csv", [1]);
        server.AddFile("/data/archive/b.csv", [2]);
        temp.WriteFile("orphan.tmp", [0]);

        var client = new FakeRemoteClient(Site, server);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var plan = await SynchronizationPlanner.PlanAsync(client, temp.Path, "/data", SyncDirection.RemoteToLocal, new SyncOptions { DeleteExtraneous = true }, TestContext.Current.CancellationToken);

        Assert.Equal(2, plan.Transfers.Count);
        Assert.All(plan.Transfers, t => Assert.Equal(TransferDirection.Download, t.Direction));
        Assert.Single(plan.LocalDeletions, p => p.EndsWith("orphan.tmp", StringComparison.Ordinal));
    }
}

public class RemoteEditManagerTests
{
    [Fact]
    public async Task RaisesFileChanged_WhenEditedFileIsSaved()
    {
        using var temp = new TempDirectory();
        using var manager = new RemoteEditManager(temp.Combine("edit"), TimeSpan.FromMilliseconds(100));
        var site = new SiteProfile { Host = "h" };
        var local = manager.CreateLocalPath(site, "/var/www/index.html");
        await File.WriteAllTextAsync(local, "v1", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(local, DateTime.UtcNow.AddMinutes(-1));

        var changed = new TaskCompletionSource<RemoteEditEntry>();
        manager.FileChanged += (_, e) => changed.TrySetResult(e);
        manager.Watch(site, "/var/www/index.html", local);
        Assert.Single(manager.Entries);

        await File.WriteAllTextAsync(local, "v2", TestContext.Current.CancellationToken);
        var entry = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("/var/www/index.html", entry.RemotePath);

        manager.StopWatching(local);
        Assert.Empty(manager.Entries);
    }
}
