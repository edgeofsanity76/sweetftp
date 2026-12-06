using SweetFtp.Core.Models;

namespace SweetFtp.Core.Remote;

/// <summary>
/// A single connection to a server. Implementations are not thread safe: one operation at a time.
/// Use several clients (see <see cref="Transfers.ConnectionPool"/>) for parallel transfers.
/// </summary>
public interface IRemoteClient : IAsyncDisposable
{
    SiteProfile Site { get; }

    bool IsConnected { get; }

    /// <summary>True if <see cref="SetPermissionsAsync"/> is supported.</summary>
    bool SupportsPermissions { get; }

    /// <summary>True if <see cref="ExecuteCommandAsync"/> is supported.</summary>
    bool SupportsCommands { get; }

    /// <summary>Server greeting / system information after connecting.</summary>
    string? ServerInfo { get; }

    event EventHandler<LogEntry>? Log;

    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync();

    Task<string> GetWorkingDirectoryAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Returns information about a single path, or null if it does not exist.</summary>
    Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Creates the directory and any missing parents. Succeeds if it already exists.</summary>
    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default);

    Task DeleteFileAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Deletes a directory and everything in it.</summary>
    Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default);

    Task RenameAsync(string fromPath, string toPath, CancellationToken cancellationToken = default);

    /// <param name="octalDigits">Permissions as octal digits, e.g. 755.</param>
    Task SetPermissionsAsync(string path, int octalDigits, CancellationToken cancellationToken = default);

    Task SetModifiedTimeAsync(string path, DateTime modifiedUtc, CancellationToken cancellationToken = default);

    /// <summary>Opens a remote file for reading, starting at <paramref name="offset"/>. Dispose the stream to finish.</summary>
    Task<Stream> OpenReadAsync(string path, long offset = 0, CancellationToken cancellationToken = default);

    /// <summary>Opens a remote file for writing (truncating unless <paramref name="append"/>). Dispose the stream to finish.</summary>
    Task<Stream> OpenWriteAsync(string path, bool append = false, CancellationToken cancellationToken = default);

    /// <summary>Sends a raw protocol command (FTP: SITE, etc.) and returns the server's reply.</summary>
    Task<string> ExecuteCommandAsync(string command, CancellationToken cancellationToken = default);

    /// <summary>Lightweight no-op to keep the connection alive.</summary>
    Task KeepAliveAsync(CancellationToken cancellationToken = default);
}

/// <summary>Creates (unconnected) clients for a site.</summary>
public interface IRemoteClientFactory
{
    IRemoteClient Create(SiteProfile site);
}

/// <summary>Raised for errors the user can fix (bad password, host not found...). Not retried.</summary>
public sealed class RemoteAuthenticationException(string message, Exception? inner = null) : Exception(message, inner);
