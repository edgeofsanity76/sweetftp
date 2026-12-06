using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Utilities;

namespace SweetFtp.App.ViewModels;

/// <summary>
/// The remote pane. Owns the "browsing" connection; all operations on it are serialized,
/// and a dropped connection is re-established automatically once.
/// </summary>
public sealed class RemotePaneViewModel : FilePaneViewModel
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IRemoteClient? _client;

    public override string Title => Site?.Name ?? "Not connected";

    public override bool IsRemote => true;

    public SiteProfile? Site => _client?.Site;

    public bool IsConnected => _client is not null;

    public bool SupportsPermissions => _client?.SupportsPermissions == true;

    public bool SupportsCommands => _client?.SupportsCommands == true;

    public event EventHandler<LogEntry>? Log;

    public override string? GetParentPath(string path) => string.IsNullOrEmpty(path) || RemotePath.IsRoot(path) ? null : RemotePath.GetParent(path);

    public override string Combine(string directory, string name) => RemotePath.Combine(directory, name);

    public void Attach(IRemoteClient client)
    {
        _client = client;
        client.Log += OnClientLog;
        OnPropertyChanged(nameof(Site));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SupportsPermissions));
    }

    public async Task DetachAsync()
    {
        var client = _client;
        _client = null;
        Clear();
        OnPropertyChanged(nameof(Site));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(Title));
        if (client is not null)
        {
            client.Log -= OnClientLog;
            await _lock.WaitAsync();
            try
            {
                await Task.Run(async () => await client.DisposeAsync());
            }
            catch (Exception)
            {
                // Ignore errors on disconnect.
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    /// <summary>Runs an operation on the browsing connection (off the UI thread).</summary>
    public async Task<T> RunAsync<T>(Func<IRemoteClient, Task<T>> operation)
    {
        var client = _client ?? throw new InvalidOperationException("Not connected to a server.");
        await _lock.WaitAsync();
        try
        {
            return await Task.Run(async () =>
            {
                if (!client.IsConnected)
                {
                    RaiseLog(LogLevel.Warning, "Connection lost — reconnecting...");
                    await client.ConnectAsync();
                }

                try
                {
                    return await operation(client);
                }
                catch (Exception ex) when (!client.IsConnected && ex is IOException or TimeoutException or System.Net.Sockets.SocketException or InvalidOperationException)
                {
                    RaiseLog(LogLevel.Warning, $"{ex.Message} — reconnecting...");
                    await client.ConnectAsync();
                    return await operation(client);
                }
            });
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task RunAsync(Func<IRemoteClient, Task> operation) => RunAsync(async c =>
    {
        await operation(c);
        return true;
    });

    /// <summary>Sends a keep-alive if the connection is idle.</summary>
    public async Task KeepAliveAsync()
    {
        var client = _client;
        if (client is null || !await _lock.WaitAsync(0))
        {
            return;
        }

        try
        {
            await Task.Run(() => client.KeepAliveAsync());
        }
        catch (Exception ex)
        {
            RaiseLog(LogLevel.Warning, "Keep-alive failed: " + ex.Message);
        }
        finally
        {
            _lock.Release();
        }
    }

    protected override async Task<List<FileEntry>> LoadEntriesAsync(string path)
    {
        var items = await RunAsync(c => c.ListAsync(path));
        return items.Select(ToEntry).ToList();
    }

    public static FileEntry ToEntry(RemoteItem item) => new()
    {
        Name = item.Name,
        FullPath = item.FullPath,
        Kind = item.Type switch
        {
            RemoteItemType.Directory => EntryKind.Directory,
            RemoteItemType.Link => EntryKind.Link,
            _ => EntryKind.File,
        },
        Size = item.Size,
        Modified = item.ModifiedUtc?.ToLocalTime(),
        Permissions = item.Permissions,
        Owner = string.IsNullOrEmpty(item.Owner) ? null : $"{item.Owner}:{item.Group}",
        IsHidden = item.Name.StartsWith('.'),
        Remote = item,
    };

    private void OnClientLog(object? sender, LogEntry e) => Log?.Invoke(this, e);

    private void RaiseLog(LogLevel level, string message) => Log?.Invoke(this, LogEntry.Create(level, message, Site?.Host));
}
