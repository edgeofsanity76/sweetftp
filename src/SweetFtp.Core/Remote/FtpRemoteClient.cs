using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FluentFTP;
using FluentFTP.Exceptions;
using SweetFtp.Core.Models;
using SweetFtp.Core.Utilities;
using CoreLogLevel = SweetFtp.Core.Models.LogLevel;

namespace SweetFtp.Core.Remote;

/// <summary>FTP, FTPS (explicit) and FTPS (implicit) client built on FluentFTP.</summary>
public sealed class FtpRemoteClient : IRemoteClient
{
    private readonly IServerIdentityVerifier _verifier;
    private readonly AsyncFtpClient _client;
    private bool _certificateRejected;

    public FtpRemoteClient(SiteProfile site, IServerIdentityVerifier verifier)
    {
        Site = site;
        _verifier = verifier;

        var config = CreateConfig(site);

        _client = new AsyncFtpClient(site.Host, site.EffectiveUsername, site.EffectivePassword ?? string.Empty, site.EffectivePort, config);
        _client.Encoding = ResolveEncoding(site.Encoding);
        _client.LegacyLogger = OnFluentLog;
        _client.ValidateCertificate += OnValidateCertificate;
    }

    internal static FtpConfig CreateConfig(SiteProfile site)
    {
        var timeoutMs = Math.Clamp(site.TimeoutSeconds, 5, 600) * 1000;
        return new FtpConfig
        {
            EncryptionMode = site.Protocol switch
            {
                RemoteProtocol.FtpsExplicit => FtpEncryptionMode.Explicit,
                RemoteProtocol.FtpsImplicit => FtpEncryptionMode.Implicit,
                _ => FtpEncryptionMode.None,
            },
            DataConnectionType = site.DataConnectionMode == DataConnectionMode.Active ? FtpDataConnectionType.AutoActive : FtpDataConnectionType.AutoPassive,
            ValidateAnyCertificate = site.IgnoreCertificateErrors,
            SslProtocols = SslProtocols.None, // let the OS pick (TLS 1.2 / 1.3)
            ConnectTimeout = timeoutMs,
            ReadTimeout = timeoutMs,
            DataConnectionConnectTimeout = timeoutMs,
            DataConnectionReadTimeout = timeoutMs,
            SocketKeepAlive = true,
            RetryAttempts = 1,

            // FluentFTP's path sanitizer has false positives on real file names: its traversal check rejects any
            // name containing "..", such as "Video ... Part 2.mp4", and URL decoding would turn "100%25.txt"
            // into "100%.txt", and the Unicode-spoofing check rejects names with emoji joiners or right-to-left
            // text. The paths come from the user and the server's own listings, so going "up" is
            // allowed anyway, and downloaded names are made safe locally (LocalPathHelper.SanitizeFileName).
            // The checks that stop command injection (control characters, multi-line paths) stay on.
            SanitizeTraversal = false,
            SanitizeUrlEncoding = false,
            SanitizeUnicodeSpoofing = false,
        };
    }

    public SiteProfile Site { get; }

    public bool IsConnected => _client.IsConnected;

    public bool SupportsPermissions => true;

    public bool SupportsCommands => true;

    public string? ServerInfo { get; private set; }

    public event EventHandler<LogEntry>? Log;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        _certificateRejected = false;
        try
        {
            await _client.Connect(cancellationToken).ConfigureAwait(false);
            ServerInfo = $"{_client.ServerType} ({_client.SystemType})";
            RaiseLog(CoreLogLevel.Success, $"Connected to {Site.DisplayUrl}{(Site.IsSecure ? " (TLS)" : string.Empty)}");
        }
        catch (FtpAuthenticationException ex)
        {
            throw new RemoteAuthenticationException($"Login failed: {ex.Message}", ex);
        }
        catch (AuthenticationException ex) when (_certificateRejected)
        {
            throw new RemoteAuthenticationException("The server's certificate was rejected.", ex);
        }
    }

    public async Task DisconnectAsync()
    {
        if (_client.IsConnected)
        {
            try
            {
                await _client.Disconnect().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RaiseLog(CoreLogLevel.Warning, "Disconnect: " + ex.Message);
            }
        }
    }

    public Task<string> GetWorkingDirectoryAsync(CancellationToken cancellationToken = default) => _client.GetWorkingDirectory(cancellationToken);

    public async Task<IReadOnlyList<RemoteItem>> ListAsync(string path, CancellationToken cancellationToken = default)
    {
        var items = await _client.GetListing(path, FtpListOption.AllFiles, cancellationToken).ConfigureAwait(false);
        return items.Where(i => i.Name is not ("." or "..")).Select(Map).ToList();
    }

    public async Task<RemoteItem?> GetItemAsync(string path, CancellationToken cancellationToken = default)
    {
        path = RemotePath.Normalize(path);
        if (path == "/")
        {
            return new RemoteItem("/", "/", RemoteItemType.Directory, 0, null);
        }

        try
        {
            var info = await _client.GetObjectInfo(path, true, cancellationToken).ConfigureAwait(false);
            if (info is not null)
            {
                return Map(info);
            }
        }
        catch (FtpCommandException)
        {
            // MLST not supported or path missing: fall through to SIZE / listing.
        }

        if (await _client.FileExists(path, cancellationToken).ConfigureAwait(false))
        {
            var size = await _client.GetFileSize(path, -1, cancellationToken).ConfigureAwait(false);
            DateTime? modified = null;
            try
            {
                var m = await _client.GetModifiedTime(path, cancellationToken).ConfigureAwait(false);
                modified = m == DateTime.MinValue ? null : DateTime.SpecifyKind(m, DateTimeKind.Utc);
            }
            catch (FtpCommandException)
            {
            }

            return new RemoteItem(RemotePath.GetFileName(path), path, RemoteItemType.File, size, modified);
        }

        if (await _client.DirectoryExists(path, cancellationToken).ConfigureAwait(false))
        {
            return new RemoteItem(RemotePath.GetFileName(path), path, RemoteItemType.Directory, 0, null);
        }

        return null;
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        await _client.CreateDirectory(path, true, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default) => _client.DeleteFile(path, cancellationToken);

    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default) => _client.DeleteDirectory(path, cancellationToken);

    public Task RenameAsync(string fromPath, string toPath, CancellationToken cancellationToken = default) => _client.Rename(fromPath, toPath, cancellationToken);

    public Task SetPermissionsAsync(string path, int octalDigits, CancellationToken cancellationToken = default) => _client.Chmod(path, octalDigits, cancellationToken);

    public async Task SetModifiedTimeAsync(string path, DateTime modifiedUtc, CancellationToken cancellationToken = default)
    {
        await _client.SetModifiedTime(path, DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc), cancellationToken).ConfigureAwait(false);
    }

    public async Task<Stream> OpenReadAsync(string path, long offset = 0, CancellationToken cancellationToken = default)
    {
        // Closing the FtpDataStream reads (and discards) the server's transfer reply.
        return await _client.OpenRead(path, FtpDataType.Binary, offset, true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Stream> OpenWriteAsync(string path, bool append = false, CancellationToken cancellationToken = default)
    {
        return append
            ? await _client.OpenAppend(path, FtpDataType.Binary, true, cancellationToken).ConfigureAwait(false)
            : await _client.OpenWrite(path, FtpDataType.Binary, false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ExecuteCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        var reply = await _client.Execute(command, cancellationToken).ConfigureAwait(false);
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(reply.InfoMessages))
        {
            text.AppendLine(reply.InfoMessages.Trim());
        }

        text.Append(reply.Code).Append(' ').Append(reply.Message);
        return text.ToString();
    }

    public async Task KeepAliveAsync(CancellationToken cancellationToken = default)
    {
        if (_client.IsConnected)
        {
            await _client.Execute("NOOP", cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _client.ValidateCertificate -= OnValidateCertificate;
        await DisconnectAsync().ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
    }

    internal static RemoteItem Map(FtpListItem item)
    {
        var type = item.Type switch
        {
            FtpObjectType.Directory => RemoteItemType.Directory,
            FtpObjectType.Link => RemoteItemType.Link,
            _ => RemoteItemType.File,
        };

        // A link to a directory behaves like a directory for browsing.
        if (type == RemoteItemType.Link && item.LinkObject?.Type == FtpObjectType.Directory)
        {
            type = RemoteItemType.Directory;
        }

        string? permissions = item.RawPermissions;
        if (string.IsNullOrWhiteSpace(permissions) && item.Chmod > 0)
        {
            permissions = Permissions.ToSymbolic(Permissions.OctalDigitsToMode(item.Chmod));
        }

        DateTime? modified = item.Modified == DateTime.MinValue ? null : DateTime.SpecifyKind(item.Modified, DateTimeKind.Utc);
        return new RemoteItem(item.Name, item.FullName, type, Math.Max(0, item.Size), modified, permissions, item.RawOwner, item.RawGroup, item.LinkTarget);
    }

    private static Encoding ResolveEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    private void OnValidateCertificate(FluentFTP.Client.BaseClient.BaseFtpClient control, FtpSslValidationEventArgs e)
    {
        if (Site.IgnoreCertificateErrors)
        {
            e.Accept = true;
            return;
        }

        var cert = e.Certificate is X509Certificate2 c2 ? c2 : new X509Certificate2(e.Certificate);
        var fingerprint = Convert.ToHexString(SHA256.HashData(cert.RawData));
        var identity = new ServerIdentity(
            Site.Host,
            Site.EffectivePort,
            ServerIdentityKind.TlsCertificate,
            FormatFingerprint(fingerprint),
            cert.PublicKey.Oid.FriendlyName ?? "X.509",
            $"Subject: {cert.Subject}\nIssuer: {cert.Issuer}\nValid: {cert.NotBefore:d} – {cert.NotAfter:d}\nErrors: {(e.PolicyErrors == System.Net.Security.SslPolicyErrors.None ? "none" : e.PolicyErrors.ToString())}",
            e.PolicyErrors == System.Net.Security.SslPolicyErrors.None);

        e.Accept = _verifier.Verify(identity);
        _certificateRejected = !e.Accept;
    }

    internal static string FormatFingerprint(string hex) =>
        string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));

    private void OnFluentLog(FtpTraceLevel level, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var trimmed = message.Trim();
        var mapped = level switch
        {
            FtpTraceLevel.Error => CoreLogLevel.Error,
            FtpTraceLevel.Warn => CoreLogLevel.Warning,
            _ when trimmed.StartsWith("Command:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith(">", StringComparison.Ordinal) => CoreLogLevel.Command,
            _ when trimmed.StartsWith("Response:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("<", StringComparison.Ordinal) => CoreLogLevel.Response,
            FtpTraceLevel.Verbose => (CoreLogLevel?)null,
            _ => CoreLogLevel.Info,
        };

        if (mapped is { } l)
        {
            RaiseLog(l, trimmed);
        }
    }

    private void RaiseLog(CoreLogLevel level, string message) => Log?.Invoke(this, LogEntry.Create(level, message, Site.Host));
}
