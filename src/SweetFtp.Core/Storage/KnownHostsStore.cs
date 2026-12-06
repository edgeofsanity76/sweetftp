using SweetFtp.Core.Models;

namespace SweetFtp.Core.Storage;

/// <summary>
/// Remembers trusted SSH host keys and TLS certificates ("trust on first use").
/// </summary>
public sealed class KnownHostsStore
{
    private readonly Lock _gate = new();
    private Dictionary<string, string> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public KnownHostsStore(string filePath) => FilePath = filePath;

    public static string DefaultPath => Path.Combine(JsonFile.AppDataDirectory, "known_hosts.json");

    public string FilePath { get; }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var data = await JsonFile.ReadAsync<Dictionary<string, string>>(FilePath, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _hosts = new Dictionary<string, string>(data ?? [], StringComparer.OrdinalIgnoreCase);
        }
    }

    public Task SaveAsync(CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> snapshot;
        lock (_gate)
        {
            snapshot = new Dictionary<string, string>(_hosts);
        }

        return JsonFile.WriteAsync(FilePath, snapshot, cancellationToken);
    }

    public HostTrustStatus Check(ServerIdentity identity)
    {
        lock (_gate)
        {
            if (!_hosts.TryGetValue(Key(identity), out var known))
            {
                return HostTrustStatus.Unknown;
            }

            return string.Equals(known, identity.Fingerprint, StringComparison.OrdinalIgnoreCase) ? HostTrustStatus.Trusted : HostTrustStatus.Changed;
        }
    }

    public void Trust(ServerIdentity identity)
    {
        lock (_gate)
        {
            _hosts[Key(identity)] = identity.Fingerprint;
        }
    }

    public bool Forget(ServerIdentity identity)
    {
        lock (_gate)
        {
            return _hosts.Remove(Key(identity));
        }
    }

    private static string Key(ServerIdentity identity) => $"{identity.Kind}/{identity.HostKey}";
}

/// <summary>
/// Verifier that consults a <see cref="KnownHostsStore"/> and, when the identity is unknown or changed,
/// asks the user through <paramref name="prompt"/>. Prompts are serialized, and "trust once" answers are
/// remembered for the rest of the session so parallel transfer connections do not ask again.
/// </summary>
public sealed class KnownHostsVerifier(KnownHostsStore store, Func<ServerIdentity, HostTrustStatus, HostPromptResult> prompt) : IServerIdentityVerifier
{
    private readonly SemaphoreSlim _promptGate = new(1, 1);
    private readonly HashSet<string> _sessionTrusted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sessionRejected = new(StringComparer.OrdinalIgnoreCase);

    public bool Verify(ServerIdentity identity)
    {
        if (TryDecideWithoutPrompt(identity, out var decided, out var status))
        {
            return decided;
        }

        _promptGate.Wait();
        try
        {
            // Another connection may have asked while we were waiting.
            if (TryDecideWithoutPrompt(identity, out decided, out status))
            {
                return decided;
            }

            var answer = prompt(identity, status);
            var key = SessionKey(identity);
            lock (_sessionTrusted)
            {
                if (answer == HostPromptResult.Reject)
                {
                    _sessionRejected.Add(key);
                }
                else
                {
                    _sessionTrusted.Add(key);
                }
            }

            if (answer == HostPromptResult.TrustAlways)
            {
                store.Trust(identity);
                _ = store.SaveAsync();
            }

            return answer is HostPromptResult.TrustAlways or HostPromptResult.TrustOnce;
        }
        finally
        {
            _promptGate.Release();
        }
    }

    /// <summary>Forgets session decisions (e.g. so a rejected host can be asked about again).</summary>
    public void ResetSession()
    {
        lock (_sessionTrusted)
        {
            _sessionTrusted.Clear();
            _sessionRejected.Clear();
        }
    }

    private bool TryDecideWithoutPrompt(ServerIdentity identity, out bool decision, out HostTrustStatus status)
    {
        status = store.Check(identity);
        decision = true;
        if (status == HostTrustStatus.Trusted)
        {
            return true;
        }

        // A certificate trusted by Windows that we have not pinned is fine.
        if (status == HostTrustStatus.Unknown && identity.Kind == ServerIdentityKind.TlsCertificate && identity.TrustedBySystem)
        {
            return true;
        }

        var key = SessionKey(identity);
        lock (_sessionTrusted)
        {
            if (_sessionTrusted.Contains(key))
            {
                return true;
            }

            if (_sessionRejected.Contains(key))
            {
                decision = false;
                return true;
            }
        }

        return false;
    }

    private static string SessionKey(ServerIdentity identity) => $"{identity.Kind}/{identity.HostKey}/{identity.Fingerprint}";
}

public enum HostPromptResult
{
    Reject,
    TrustOnce,
    TrustAlways,
}
