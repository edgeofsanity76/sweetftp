namespace SweetFtp.Core.Models;

public enum ServerIdentityKind
{
    TlsCertificate,
    SshHostKey,
}

/// <summary>Identifying information presented by a server (TLS certificate or SSH host key).</summary>
public sealed record ServerIdentity(
    string Host,
    int Port,
    ServerIdentityKind Kind,
    string Fingerprint,
    string Algorithm,
    string Details,
    bool TrustedBySystem)
{
    public string HostKey => $"{Host.ToLowerInvariant()}:{Port}";
}

public enum HostTrustStatus
{
    /// <summary>Never seen this host before.</summary>
    Unknown,
    /// <summary>Fingerprint matches what was previously trusted.</summary>
    Trusted,
    /// <summary>Fingerprint differs from what was previously trusted (possible MITM!).</summary>
    Changed,
}

/// <summary>Decides whether a server identity is acceptable. Called on a background thread.</summary>
public interface IServerIdentityVerifier
{
    bool Verify(ServerIdentity identity);
}

/// <summary>Accepts everything. Only for tests or when the user explicitly opts out of verification.</summary>
public sealed class AcceptAllVerifier : IServerIdentityVerifier
{
    public static AcceptAllVerifier Instance { get; } = new();

    public bool Verify(ServerIdentity identity) => true;
}
