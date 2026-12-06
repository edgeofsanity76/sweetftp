using System.Collections.Concurrent;
using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Utilities;

namespace SweetFtp.Tests.Fakes;

/// <summary>An in-memory "server" shared by all <see cref="FakeRemoteClient"/>s created from one factory.</summary>
public sealed class FakeServer
{
    public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, DateTime> Modified { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, byte> Directories { get; } = new(StringComparer.Ordinal) { ["/"] = 0 };

    public ConcurrentDictionary<string, int> PermissionsSet { get; } = new(StringComparer.Ordinal);

    /// <summary>Delay per 64 KB chunk to simulate a slow link.</summary>
    public TimeSpan ChunkDelay { get; set; }

    /// <summary>Number of upcoming stream reads/writes that throw an IOException mid-transfer.</summary>
    public int FailNextTransfers;

    /// <summary>
    /// Number of upcoming streams whose close never completes after the data has been delivered, like an FTP
    /// server whose "226 Transfer complete" reply is lost because the idle control connection was dropped.
    /// </summary>
    public int HangOnCloseCount;

    /// <summary>Releases streams stuck in close (tests set this when they finish).</summary>
    public ManualResetEventSlim HungCloseRelease { get; } = new(false);

    public int ConnectCount;

    public int ConcurrentStreams;

    public int MaxConcurrentStreams;

    public bool RejectLogin { get; set; }

    /// <summary>Every stream fails before transferring any data.</summary>
    public bool FailAtStart { get; set; }

    public void AddFile(string path, byte[] content, DateTime? modifiedUtc = null)
    {
        path = RemotePath.Normalize(path);
        for (var d = RemotePath.GetParent(path); d != "/"; d = RemotePath.GetParent(d))
        {
            Directories[d] = 0;
        }

        Files[path] = content;
        Modified[path] = modifiedUtc ?? DateTime.UtcNow;
    }

    internal void StreamOpened()
    {
        var now = Interlocked.Increment(ref ConcurrentStreams);
        int max;
        while (now > (max = MaxConcurrentStreams) && Interlocked.CompareExchange(ref MaxConcurrentStreams, now, max) != max)
        {
        }
    }

    internal void StreamClosed() => Interlocked.Decrement(ref ConcurrentStreams);

    internal bool ShouldFail() => TakeOne(ref FailNextTransfers);

    internal bool ShouldHangOnClose() => TakeOne(ref HangOnCloseCount);

    private static bool TakeOne(ref int counter)
    {
        while (true)
        {
            var current = counter;
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref counter, current - 1, current) == current)
            {
                return true;
            }
        }
    }
}

public sealed class FakeClientFactory(FakeServer server) : IRemoteClientFactory
{
    public IRemoteClient Create(SiteProfile site) => new FakeRemoteClient(site, server);
}

public sealed class FakeRemoteClient(SiteProfile site, FakeServer server) : IRemoteClient
{
    public SiteProfile Site { get; } = site;

    public bool IsConnected { get; private set; }

    public bool SupportsPermissions => true;

    public bool SupportsCommands => false;

    public string? ServerInfo => "Fake";

    public event EventHandler<LogEntry>? Log;

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (server.RejectLogin)
        {
            throw new RemoteAuthenticationException("Login incorrect.");
        }

        Interlocked.Increment(ref server.ConnectCount);
        IsConnected = true;
        Log?.Invoke(this, LogEntry.Create(LogLevel.Info, "connected"));
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        IsConnected = false;
        return Task.CompletedTask;
    }

    public Task<string> GetWorkingDirectoryAsync(CancellationToken cancellationToken = default) => Task.FromResult("/");

    public Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken = default)
    {
        path = RemotePath.Normalize(path);
        if (!server.Directories.ContainsKey(path))
        {
            throw new IOException("550 No such directory");
        }

        var items = new List<RemoteItem>();
        foreach (var dir in server.Directories.Keys.Where(d => d != "/" && RemotePath.GetParent(d) == path))
        {
            items.Add(new RemoteItem(RemotePath.GetFileName(dir), dir, RemoteItemType.Directory, 0, null));
        }

        foreach (var (file, content) in server.Files.Where(f => RemotePath.GetParent(f.Key) == path))
        {
            items.Add(new RemoteItem(RemotePath.GetFileName(file), file, RemoteItemType.File, content.Length, server.Modified.GetValueOrDefault(file)));
        }

        return Task.FromResult<IReadOnlyList<RemoteItem>>(items);
    }

    public Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken = default)
    {
        path = RemotePath.Normalize(path);
        if (server.Files.TryGetValue(path, out var content))
        {
            return Task.FromResult<RemoteItem?>(new RemoteItem(RemotePath.GetFileName(path), path, RemoteItemType.File, content.Length, server.Modified.GetValueOrDefault(path)));
        }

        if (server.Directories.ContainsKey(path))
        {
            return Task.FromResult<RemoteItem?>(new RemoteItem(RemotePath.GetFileName(path), path, RemoteItemType.Directory, 0, null));
        }

        return Task.FromResult<RemoteItem?>(null);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        for (var d = RemotePath.Normalize(path); d != "/"; d = RemotePath.GetParent(d))
        {
            server.Directories[d] = 0;
        }

        return Task.CompletedTask;
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        server.Files.TryRemove(RemotePath.Normalize(path), out _);
        return Task.CompletedTask;
    }

    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        var prefix = RemotePath.Normalize(path);
        foreach (var f in server.Files.Keys.Where(k => k.StartsWith(prefix + "/", StringComparison.Ordinal)))
        {
            server.Files.TryRemove(f, out _);
        }

        foreach (var d in server.Directories.Keys.Where(k => k == prefix || k.StartsWith(prefix + "/", StringComparison.Ordinal)))
        {
            server.Directories.TryRemove(d, out _);
        }

        return Task.CompletedTask;
    }

    public Task RenameAsync(string fromPath, string toPath, CancellationToken cancellationToken = default)
    {
        if (server.Files.TryRemove(RemotePath.Normalize(fromPath), out var content))
        {
            server.Files[RemotePath.Normalize(toPath)] = content;
        }

        return Task.CompletedTask;
    }

    public Task SetPermissionsAsync(string path, int octalDigits, CancellationToken cancellationToken = default)
    {
        server.PermissionsSet[RemotePath.Normalize(path)] = octalDigits;
        return Task.CompletedTask;
    }

    public Task SetModifiedTimeAsync(string path, DateTime modifiedUtc, CancellationToken cancellationToken = default)
    {
        server.Modified[RemotePath.Normalize(path)] = modifiedUtc;
        return Task.CompletedTask;
    }

    public Task<Stream> OpenReadAsync(string path, long offset = 0, CancellationToken cancellationToken = default)
    {
        path = RemotePath.Normalize(path);
        if (!server.Files.TryGetValue(path, out var content))
        {
            throw new FileNotFoundException(path);
        }

        server.StreamOpened();
        return Task.FromResult<Stream>(new FakeStream(server, content.AsSpan((int)offset).ToArray(), null));
    }

    public Task<Stream> OpenWriteAsync(string path, bool append = false, CancellationToken cancellationToken = default)
    {
        path = RemotePath.Normalize(path);
        var existing = append && server.Files.TryGetValue(path, out var e) ? e : [];
        server.StreamOpened();
        var stream = new FakeStream(server, null, bytes =>
        {
            server.Files[path] = [.. existing, .. bytes];
            server.Modified[path] = DateTime.UtcNow;
        });
        return Task.FromResult<Stream>(stream);
    }

    public Task<string> ExecuteCommandAsync(string command, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task KeepAliveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }

    /// <summary>A stream that reads from a buffer, or collects writes; commits partial writes even on failure (like a real server).</summary>
    private sealed class FakeStream : Stream
    {
        private readonly FakeServer _server;
        private readonly MemoryStream _inner;
        private readonly Action<byte[]>? _commit;
        private readonly bool _failMidway;
        private readonly bool _hangOnClose;
        private bool _closed;

        public FakeStream(FakeServer server, byte[]? readContent, Action<byte[]>? commit)
        {
            _server = server;
            _commit = commit;
            _inner = readContent is null ? new MemoryStream() : new MemoryStream(readContent, writable: false);
            _failMidway = server.ShouldFail();
            _hangOnClose = server.ShouldHangOnClose();
        }

        public override bool CanRead => _commit is null;

        public override bool CanSeek => false;

        public override bool CanWrite => _commit is not null;

        public override long Length => _inner.Length;

        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await SimulateAsync(cancellationToken);
            if (_server.FailAtStart || (_failMidway && _inner.Position >= _inner.Length / 2))
            {
                throw new IOException("Simulated connection reset");
            }

            return await _inner.ReadAsync(buffer[..Math.Min(buffer.Length, 64 * 1024)], cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await SimulateAsync(cancellationToken);
            if (_server.FailAtStart || (_failMidway && _inner.Length > 0))
            {
                throw new IOException("Simulated connection reset");
            }

            await _inner.WriteAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_closed)
            {
                _closed = true;
                _commit?.Invoke(_inner.ToArray());
                _server.StreamClosed();
                if (_hangOnClose)
                {
                    _server.HungCloseRelease.Wait(TimeSpan.FromSeconds(30));
                }
            }

            base.Dispose(disposing);
        }

        private Task SimulateAsync(CancellationToken cancellationToken) =>
            _server.ChunkDelay > TimeSpan.Zero ? Task.Delay(_server.ChunkDelay, cancellationToken) : Task.CompletedTask;
    }
}
