using SweetFtp.Core.Models;
using SweetFtp.Core.Security;

namespace SweetFtp.Core.Storage;

/// <summary>
/// Persists favourite sites to a JSON file. Passwords and key passphrases are encrypted with an
/// <see cref="ISecretProtector"/> (DPAPI on Windows) and are never written in plain text.
/// </summary>
public sealed class SiteStore
{
    private readonly ISecretProtector _protector;
    private readonly Lock _gate = new();
    private List<SiteProfile> _sites = [];

    public SiteStore(string filePath, ISecretProtector protector)
    {
        FilePath = filePath;
        _protector = protector;
    }

    public static string DefaultPath => Path.Combine(JsonFile.AppDataDirectory, "sites.json");

    public string FilePath { get; }

    public event EventHandler? Changed;

    public IReadOnlyList<SiteProfile> Sites
    {
        get
        {
            lock (_gate)
            {
                return _sites.OrderBy(s => s.Folder ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
        }
    }

    public IReadOnlyList<string> Folders
    {
        get
        {
            lock (_gate)
            {
                return _sites.Select(s => s.Folder).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!)
                    .Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var file = await JsonFile.ReadAsync<SiteFile>(FilePath, cancellationToken).ConfigureAwait(false);
        var sites = file?.Sites ?? [];
        foreach (var site in sites)
        {
            site.Password = TryUnprotect(site.ProtectedPassword);
            site.PrivateKeyPassphrase = TryUnprotect(site.ProtectedPrivateKeyPassphrase);
        }

        lock (_gate)
        {
            _sites = sites;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        List<SiteProfile> snapshot;
        lock (_gate)
        {
            snapshot = _sites.Select(s => s.Clone()).ToList();
        }

        foreach (var site in snapshot)
        {
            site.ProtectedPassword = site.LogonType is LogonType.Normal or LogonType.KeyFile && !string.IsNullOrEmpty(site.Password)
                ? _protector.Protect(site.Password)
                : null;
            site.ProtectedPrivateKeyPassphrase = !string.IsNullOrEmpty(site.PrivateKeyPassphrase)
                ? _protector.Protect(site.PrivateKeyPassphrase)
                : null;
        }

        await JsonFile.WriteAsync(FilePath, new SiteFile { Version = 1, Sites = snapshot }, cancellationToken).ConfigureAwait(false);
    }

    public SiteProfile? Find(Guid id)
    {
        lock (_gate)
        {
            return _sites.FirstOrDefault(s => s.Id == id);
        }
    }

    /// <summary>Adds the site, or replaces the stored site with the same id.</summary>
    public void AddOrUpdate(SiteProfile site)
    {
        ArgumentNullException.ThrowIfNull(site);
        lock (_gate)
        {
            var index = _sites.FindIndex(s => s.Id == site.Id);
            if (index >= 0)
            {
                _sites[index] = site;
            }
            else
            {
                _sites.Add(site);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void AddRange(IEnumerable<SiteProfile> sites)
    {
        lock (_gate)
        {
            _sites.AddRange(sites);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool Remove(Guid id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _sites.RemoveAll(s => s.Id == id) > 0;
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return removed;
    }

    /// <summary>Creates a copy of the site with a new id and a "(copy)" suffix.</summary>
    public SiteProfile Duplicate(Guid id)
    {
        var source = Find(id) ?? throw new KeyNotFoundException();
        var copy = source.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = source.Name + " (copy)";
        AddOrUpdate(copy);
        return copy;
    }

    private string? TryUnprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(value);
        }
        catch (Exception)
        {
            // Encrypted for another user/machine: the password must be re-entered.
            return null;
        }
    }

    private sealed class SiteFile
    {
        public int Version { get; set; }

        public List<SiteProfile> Sites { get; set; } = [];
    }
}
