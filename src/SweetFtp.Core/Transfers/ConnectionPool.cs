using System.Collections.Concurrent;
using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;

namespace SweetFtp.Core.Transfers;

/// <summary>
/// Keeps idle, connected clients per site so consecutive transfers can reuse connections.
/// Each client is used by one worker at a time.
/// </summary>
public sealed class ConnectionPool(IRemoteClientFactory factory) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, ConcurrentBag<IRemoteClient>> _idle = new();
    private int _disposed;

    public event EventHandler<LogEntry>? Log;

    public async Task<IRemoteClient> AcquireAsync(SiteProfile site, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var bag = _idle.GetOrAdd(site.Id, _ => []);
        while (bag.TryTake(out var pooled))
        {
            if (pooled.IsConnected)
            {
                return pooled;
            }

            await SafeDisposeAsync(pooled).ConfigureAwait(false);
        }

        var client = factory.Create(site);
        client.Log += OnClientLog;
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await SafeDisposeAsync(client).ConfigureAwait(false);
            throw;
        }

        return client;
    }

    /// <summary>Returns a client to the pool, or disposes it if it is broken.</summary>
    public async Task ReleaseAsync(IRemoteClient client, bool faulted)
    {
        if (faulted || !client.IsConnected || _disposed != 0)
        {
            await SafeDisposeAsync(client).ConfigureAwait(false);
            return;
        }

        _idle.GetOrAdd(client.Site.Id, _ => []).Add(client);
    }

    /// <summary>Disconnects all idle connections for a site (e.g. after its settings changed).</summary>
    public async Task DrainAsync(Guid siteId)
    {
        if (_idle.TryRemove(siteId, out var bag))
        {
            foreach (var client in bag)
            {
                await SafeDisposeAsync(client).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var key in _idle.Keys.ToList())
        {
            await DrainAsync(key).ConfigureAwait(false);
        }
    }

    private async Task SafeDisposeAsync(IRemoteClient client)
    {
        client.Log -= OnClientLog;

        // A broken connection can block while saying goodbye (e.g. QUIT on a dead control socket), so don't wait forever.
        var dispose = Task.Run(async () => await client.DisposeAsync().ConfigureAwait(false));
        try
        {
            await dispose.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ignore errors while tearing down a broken connection.
            _ = dispose.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    private void OnClientLog(object? sender, LogEntry e) => Log?.Invoke(this, e);
}
