using System.Text.Json.Serialization;

namespace SweetFtp.Core.Models;

/// <summary>The wire protocol used to talk to a server.</summary>
public enum RemoteProtocol
{
    /// <summary>Plain, unencrypted FTP.</summary>
    Ftp,
    /// <summary>FTP over explicit TLS (AUTH TLS, a.k.a. FTPES).</summary>
    FtpsExplicit,
    /// <summary>FTP over implicit TLS (usually port 990).</summary>
    FtpsImplicit,
    /// <summary>SSH File Transfer Protocol.</summary>
    Sftp,
}

/// <summary>How FTP data connections are opened.</summary>
public enum DataConnectionMode
{
    /// <summary>Try EPSV then PASV (recommended).</summary>
    Passive,
    /// <summary>Try EPRT then PORT.</summary>
    Active,
}

/// <summary>Logon behaviour for a site.</summary>
public enum LogonType
{
    Normal,
    Anonymous,
    /// <summary>Password is not stored and must be entered at connect time.</summary>
    AskForPassword,
    /// <summary>SFTP public key authentication.</summary>
    KeyFile,
}

/// <summary>A saved (or quick-connect) server definition.</summary>
public sealed class SiteProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "New site";

    /// <summary>Optional folder used to group sites in the site manager.</summary>
    public string? Folder { get; set; }

    public string Host { get; set; } = string.Empty;

    /// <summary>Port; 0 means "protocol default".</summary>
    public int Port { get; set; }

    public RemoteProtocol Protocol { get; set; } = RemoteProtocol.FtpsExplicit;

    public LogonType LogonType { get; set; } = LogonType.Normal;

    public string Username { get; set; } = string.Empty;

    /// <summary>Plain-text password; never written to disk (see <see cref="ProtectedPassword"/>).</summary>
    [JsonIgnore]
    public string? Password { get; set; }

    /// <summary>The password encrypted for the current Windows user.</summary>
    public string? ProtectedPassword { get; set; }

    public string? PrivateKeyPath { get; set; }

    [JsonIgnore]
    public string? PrivateKeyPassphrase { get; set; }

    public string? ProtectedPrivateKeyPassphrase { get; set; }

    public DataConnectionMode DataConnectionMode { get; set; } = DataConnectionMode.Passive;

    /// <summary>Name of the text encoding used for file names, e.g. "UTF-8".</summary>
    public string Encoding { get; set; } = "UTF-8";

    public string? InitialRemoteDirectory { get; set; }

    public string? InitialLocalDirectory { get; set; }

    /// <summary>Maximum simultaneous transfer connections; 0 uses the global setting.</summary>
    public int MaxConnections { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Accept any TLS certificate without asking (not recommended).</summary>
    public bool IgnoreCertificateErrors { get; set; }

    /// <summary>When set, remote navigation follows local navigation (and vice versa).</summary>
    public bool SynchronizedBrowsing { get; set; }

    public bool IsFavorite { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset? LastConnected { get; set; }

    [JsonIgnore]
    public int EffectivePort => Port > 0 ? Port : DefaultPort(Protocol);

    [JsonIgnore]
    public string EffectiveUsername => LogonType == LogonType.Anonymous ? "anonymous" : Username;

    [JsonIgnore]
    public string? EffectivePassword => LogonType == LogonType.Anonymous ? (string.IsNullOrEmpty(Password) ? "anonymous@sweetftp" : Password) : Password;

    [JsonIgnore]
    public bool IsSecure => Protocol != RemoteProtocol.Ftp;

    /// <summary>A URL-like display string, e.g. <c>sftp://user@example.com:22</c>.</summary>
    [JsonIgnore]
    public string DisplayUrl
    {
        get
        {
            var scheme = Protocol switch
            {
                RemoteProtocol.Sftp => "sftp",
                RemoteProtocol.FtpsImplicit => "ftps",
                RemoteProtocol.FtpsExplicit => "ftpes",
                _ => "ftp",
            };
            var user = string.IsNullOrEmpty(EffectiveUsername) ? string.Empty : Uri.EscapeDataString(EffectiveUsername) + "@";
            return $"{scheme}://{user}{Host}:{EffectivePort}";
        }
    }

    public static int DefaultPort(RemoteProtocol protocol) => protocol switch
    {
        RemoteProtocol.Sftp => 22,
        RemoteProtocol.FtpsImplicit => 990,
        _ => 21,
    };

    /// <summary>Creates a copy (including the in-memory secrets) with the same <see cref="Id"/>.</summary>
    public SiteProfile Clone() => (SiteProfile)MemberwiseClone();

    /// <summary>
    /// Parses a quick-connect address such as <c>sftp://user:pass@host:2222/path</c> or just <c>host</c>.
    /// </summary>
    public static SiteProfile FromAddress(string address, RemoteProtocol defaultProtocol = RemoteProtocol.FtpsExplicit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        address = address.Trim();
        var profile = new SiteProfile { Protocol = defaultProtocol };

        if (!address.Contains("://", StringComparison.Ordinal))
        {
            address = "ftp-default://" + address;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            throw new FormatException($"'{address}' is not a valid server address.");
        }

        profile.Protocol = uri.Scheme.ToLowerInvariant() switch
        {
            "sftp" or "ssh" => RemoteProtocol.Sftp,
            "ftps" => RemoteProtocol.FtpsImplicit,
            "ftpes" => RemoteProtocol.FtpsExplicit,
            "ftp" => RemoteProtocol.Ftp,
            _ => defaultProtocol,
        };
        profile.Host = uri.Host;
        profile.Port = uri.IsDefaultPort || uri.Port <= 0 ? 0 : uri.Port;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            profile.Username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1)
            {
                profile.Password = Uri.UnescapeDataString(parts[1]);
            }
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (!string.IsNullOrEmpty(path) && path != "/")
        {
            profile.InitialRemoteDirectory = path;
        }

        profile.Name = profile.Host;
        return profile;
    }
}
