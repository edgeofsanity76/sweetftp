using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using SweetFtp.Core.Models;
using SweetFtp.Core.Utilities;

namespace SweetFtp.Core.Remote;

/// <summary>SFTP client built on SSH.NET. Supports password, keyboard-interactive and private key authentication.</summary>
public sealed class SftpRemoteClient : IRemoteClient
{
    private readonly IServerIdentityVerifier _verifier;
    private SftpClient? _client;
    private bool _hostKeyRejected;

    public SftpRemoteClient(SiteProfile site, IServerIdentityVerifier verifier)
    {
        Site = site;
        _verifier = verifier;
    }

    public SiteProfile Site { get; }

    public bool IsConnected => _client?.IsConnected == true;

    public bool SupportsPermissions => true;

    public bool SupportsCommands => false;

    public string? ServerInfo { get; private set; }

    public event EventHandler<LogEntry>? Log;

    private SftpClient Client => _client ?? throw new InvalidOperationException("Not connected.");

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_client is not null)
        {
            _client.HostKeyReceived -= OnHostKeyReceived;
            _client.Dispose();
        }

        var methods = new List<AuthenticationMethod>();
        var user = Site.EffectiveUsername;
        if (!string.IsNullOrWhiteSpace(Site.PrivateKeyPath))
        {
            try
            {
                var keyFile = string.IsNullOrEmpty(Site.PrivateKeyPassphrase)
                    ? new PrivateKeyFile(Site.PrivateKeyPath)
                    : new PrivateKeyFile(Site.PrivateKeyPath, Site.PrivateKeyPassphrase);
                methods.Add(new PrivateKeyAuthenticationMethod(user, keyFile));
            }
            catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException)
            {
                throw new RemoteAuthenticationException($"Could not load private key '{Site.PrivateKeyPath}': {ex.Message}", ex);
            }
        }

        var password = Site.EffectivePassword;
        if (!string.IsNullOrEmpty(password))
        {
            methods.Add(new PasswordAuthenticationMethod(user, password));
            var keyboard = new KeyboardInteractiveAuthenticationMethod(user);
            keyboard.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    if (prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase))
                    {
                        prompt.Response = password;
                    }
                }
            };
            methods.Add(keyboard);
        }

        if (methods.Count == 0)
        {
            methods.Add(new NoneAuthenticationMethod(user));
        }

        var info = new ConnectionInfo(Site.Host, Site.EffectivePort, user, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(Site.TimeoutSeconds, 5, 600)),
            Encoding = ResolveEncoding(Site.Encoding),
        };

        _client = new SftpClient(info)
        {
            OperationTimeout = TimeSpan.FromSeconds(Math.Clamp(Site.TimeoutSeconds, 5, 600) * 2),
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        };
        _client.HostKeyReceived += OnHostKeyReceived;
        _hostKeyRejected = false;

        RaiseLog(LogLevel.Info, $"Connecting to {Site.DisplayUrl}...");
        try
        {
            await _client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SshAuthenticationException ex)
        {
            throw new RemoteAuthenticationException($"Login failed: {ex.Message}", ex);
        }
        catch (SshConnectionException ex) when (_hostKeyRejected)
        {
            throw new RemoteAuthenticationException("The server's host key was rejected.", ex);
        }

        ServerInfo = _client.ConnectionInfo.ServerVersion;
        RaiseLog(LogLevel.Success, $"Connected to {Site.DisplayUrl} ({ServerInfo})");
    }

    public Task DisconnectAsync()
    {
        try
        {
            if (_client?.IsConnected == true)
            {
                _client.Disconnect();
            }
        }
        catch (Exception ex)
        {
            RaiseLog(LogLevel.Warning, "Disconnect: " + ex.Message);
        }

        return Task.CompletedTask;
    }

    public Task<string> GetWorkingDirectoryAsync(CancellationToken cancellationToken = default) => Task.FromResult(Client.WorkingDirectory);

    public async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken = default)
    {
        RaiseLog(LogLevel.Command, $"LIST {path}");
        var result = new List<RemoteItem>();
        await foreach (var file in Client.ListDirectoryAsync(path, cancellationToken).ConfigureAwait(false))
        {
            if (file.Name is "." or "..")
            {
                continue;
            }

            result.Add(await MapAsync(file, cancellationToken).ConfigureAwait(false));
        }

        RaiseLog(LogLevel.Response, $"{result.Count} entries");
        return result;
    }

    public async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var file = await Client.GetAsync(path, cancellationToken).ConfigureAwait(false);
            return await MapAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        path = RemotePath.Normalize(path);
        var current = path.StartsWith('/') ? string.Empty : ".";
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current + "/" + segment;
            if (!await Client.ExistsAsync(current, cancellationToken).ConfigureAwait(false))
            {
                RaiseLog(LogLevel.Command, $"MKDIR {current}");
                await Client.CreateDirectoryAsync(current, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        RaiseLog(LogLevel.Command, $"RM {path}");
        return Client.DeleteFileAsync(path, cancellationToken);
    }

    public async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        await foreach (var child in Client.ListDirectoryAsync(path, cancellationToken).ConfigureAwait(false))
        {
            if (child.Name is "." or "..")
            {
                continue;
            }

            if (child.IsDirectory && !child.IsSymbolicLink)
            {
                await DeleteDirectoryAsync(child.FullName, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DeleteFileAsync(child.FullName, cancellationToken).ConfigureAwait(false);
            }
        }

        RaiseLog(LogLevel.Command, $"RMDIR {path}");
        await Client.DeleteDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public Task RenameAsync(string fromPath, string toPath, CancellationToken cancellationToken = default)
    {
        RaiseLog(LogLevel.Command, $"RENAME {fromPath} -> {toPath}");
        return Client.RenameFileAsync(fromPath, toPath, cancellationToken);
    }

    public Task SetPermissionsAsync(string path, int octalDigits, CancellationToken cancellationToken = default)
    {
        RaiseLog(LogLevel.Command, $"CHMOD {octalDigits} {path}");

        // SSH.NET expects the octal digits as a decimal number (e.g. 755).
        return Task.Run(() => Client.ChangePermissions(path, (short)octalDigits), cancellationToken);
    }

    public Task SetModifiedTimeAsync(string path, DateTime modifiedUtc, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Client.SetLastWriteTimeUtc(path, DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc)), cancellationToken);
    }

    public async Task<Stream> OpenReadAsync(string path, long offset = 0, CancellationToken cancellationToken = default)
    {
        var stream = await Client.OpenAsync(path, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
        if (offset > 0)
        {
            stream.Seek(offset, SeekOrigin.Begin);
        }

        return stream;
    }

    public async Task<Stream> OpenWriteAsync(string path, bool append = false, CancellationToken cancellationToken = default)
    {
        if (append)
        {
            var stream = await Client.OpenAsync(path, FileMode.OpenOrCreate, FileAccess.Write, cancellationToken).ConfigureAwait(false);
            stream.Seek(0, SeekOrigin.End);
            return stream;
        }

        return await Client.OpenAsync(path, FileMode.Create, FileAccess.Write, cancellationToken).ConfigureAwait(false);
    }

    public Task<string> ExecuteCommandAsync(string command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Raw commands are not available over SFTP.");

    // SSH.NET sends keep-alives itself (see KeepAliveInterval).
    public Task KeepAliveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            _client.HostKeyReceived -= OnHostKeyReceived;
            _ = DisconnectAsync();
            _client.Dispose();
            _client = null;
        }

        return ValueTask.CompletedTask;
    }

    private async Task<RemoteItem> MapAsync(ISftpFile file, CancellationToken cancellationToken)
    {
        var type = file.IsDirectory ? RemoteItemType.Directory : file.IsSymbolicLink ? RemoteItemType.Link : RemoteItemType.File;
        string? target = null;
        var size = file.Length;
        if (file.IsSymbolicLink)
        {
            try
            {
                // Resolve so links to directories can be browsed into.
                var attributes = await Client.GetAttributesAsync(file.FullName, cancellationToken).ConfigureAwait(false);
                if (attributes.IsDirectory)
                {
                    type = RemoteItemType.Directory;
                }
                else
                {
                    size = attributes.Size;
                }
            }
            catch (SshException)
            {
                // Broken link.
            }
        }

        return new RemoteItem(
            file.Name,
            file.FullName,
            type,
            type == RemoteItemType.Directory ? 0 : size,
            file.LastWriteTimeUtc,
            Permissions.ToSymbolic(ToMode(file.Attributes)),
            file.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            file.GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            target);
    }

    private static int ToMode(SftpFileAttributes a)
    {
        var mode = 0;
        if (a.OwnerCanRead) mode |= 0x100;
        if (a.OwnerCanWrite) mode |= 0x80;
        if (a.OwnerCanExecute) mode |= 0x40;
        if (a.GroupCanRead) mode |= 0x20;
        if (a.GroupCanWrite) mode |= 0x10;
        if (a.GroupCanExecute) mode |= 0x8;
        if (a.OthersCanRead) mode |= 0x4;
        if (a.OthersCanWrite) mode |= 0x2;
        if (a.OthersCanExecute) mode |= 0x1;
        if (a.IsUIDBitSet) mode |= 0x800;
        if (a.IsGroupIDBitSet) mode |= 0x400;
        if (a.IsStickyBitSet) mode |= 0x200;
        return mode;
    }

    private void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        var identity = new ServerIdentity(
            Site.Host,
            Site.EffectivePort,
            ServerIdentityKind.SshHostKey,
            "SHA256:" + e.FingerPrintSHA256,
            e.HostKeyName,
            $"{e.HostKeyName} {e.KeyLength}-bit\nMD5: {e.FingerPrintMD5}",
            false);

        e.CanTrust = _verifier.Verify(identity);
        _hostKeyRejected = !e.CanTrust;
        RaiseLog(e.CanTrust ? LogLevel.Info : LogLevel.Error, $"Host key {identity.Fingerprint} {(e.CanTrust ? "accepted" : "rejected")}");
    }

    private static Encoding ResolveEncoding(string? name)
    {
        try
        {
            return string.IsNullOrWhiteSpace(name) ? Encoding.UTF8 : Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    private void RaiseLog(LogLevel level, string message) => Log?.Invoke(this, LogEntry.Create(level, message, Site.Host));
}
