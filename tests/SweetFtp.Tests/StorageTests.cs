using System.Text;
using SweetFtp.Core.Models;
using SweetFtp.Core.Security;
using SweetFtp.Core.Storage;

namespace SweetFtp.Tests;

/// <summary>Reversible fake protector so tests do not depend on DPAPI.</summary>
internal sealed class ReverseProtector : ISecretProtector
{
    public string Protect(string plainText) => "rev:" + new string(plainText.Reverse().ToArray());

    public string Unprotect(string protectedText) => protectedText.StartsWith("rev:", StringComparison.Ordinal)
        ? new string(protectedText[4..].Reverse().ToArray())
        : throw new InvalidOperationException("bad");
}

public class SiteStoreTests
{
    [Fact]
    public async Task SaveAndLoad_RoundTripsSitesAndEncryptsPasswords()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("sites.json");
        var store = new SiteStore(path, new ReverseProtector());
        var site = new SiteProfile
        {
            Name = "Production",
            Folder = "Work",
            Host = "ftp.example.com",
            Protocol = RemoteProtocol.Sftp,
            Username = "deploy",
            Password = "hunter2",
            PrivateKeyPath = @"C:\keys\id_ed25519",
            PrivateKeyPassphrase = "phrase",
            IsFavorite = true,
        };
        store.AddOrUpdate(site);
        await store.SaveAsync(TestContext.Current.CancellationToken);

        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("hunter2", json);
        Assert.DoesNotContain("\"phrase\"", json);
        Assert.Contains("rev:2retnuh", json);

        var reloaded = new SiteStore(path, new ReverseProtector());
        await reloaded.LoadAsync(TestContext.Current.CancellationToken);
        var loaded = Assert.Single(reloaded.Sites);
        Assert.Equal(site.Id, loaded.Id);
        Assert.Equal("hunter2", loaded.Password);
        Assert.Equal("phrase", loaded.PrivateKeyPassphrase);
        Assert.Equal(RemoteProtocol.Sftp, loaded.Protocol);
        Assert.True(loaded.IsFavorite);
        Assert.Equal(["Work"], reloaded.Folders);
    }

    [Fact]
    public async Task AskForPassword_IsNotStored()
    {
        using var temp = new TempDirectory();
        var store = new SiteStore(temp.Combine("sites.json"), new ReverseProtector());
        store.AddOrUpdate(new SiteProfile { Host = "h", LogonType = LogonType.AskForPassword, Password = "typed-at-connect" });
        await store.SaveAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("tcennoc", await File.ReadAllTextAsync(store.FilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UndecryptablePassword_LoadsAsNull()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("sites.json");
        await File.WriteAllTextAsync(path, """{"version":1,"sites":[{"name":"x","host":"h","protectedPassword":"garbage"}]}""", TestContext.Current.CancellationToken);
        var store = new SiteStore(path, new ReverseProtector());
        await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Null(Assert.Single(store.Sites).Password);
    }

    [Fact]
    public void AddUpdateRemoveDuplicate()
    {
        var store = new SiteStore("unused.json", new ReverseProtector());
        var changes = 0;
        store.Changed += (_, _) => changes++;
        var site = new SiteProfile { Name = "A", Host = "a" };
        store.AddOrUpdate(site);
        var updated = site.Clone();
        updated.Name = "B";
        store.AddOrUpdate(updated);
        Assert.Equal("B", Assert.Single(store.Sites).Name);

        var copy = store.Duplicate(site.Id);
        Assert.NotEqual(site.Id, copy.Id);
        Assert.Equal(2, store.Sites.Count);

        Assert.True(store.Remove(site.Id));
        Assert.False(store.Remove(site.Id));
        Assert.Equal(4, changes);
    }
}

public class DpapiSecretProtectorTests
{
    [Fact]
    public void RoundTrips()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("DPAPI is Windows only");
            return;
        }

        var protector = new DpapiSecretProtector();
        var protectedText = protector.Protect("p@ssw0rd!");
        Assert.StartsWith("dpapi:", protectedText);
        Assert.DoesNotContain("p@ssw0rd", protectedText);
        Assert.Equal("p@ssw0rd!", protector.Unprotect(protectedText));
    }
}

public class FileZillaImporterTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <FileZilla3 version="3.66.0" platform="windows">
          <Servers>
            <Server>
              <Host>ftp.example.com</Host>
              <Port>21</Port>
              <Protocol>0</Protocol>
              <Type>0</Type>
              <User>alice</User>
              <Pass encoding="base64">c2VjcmV0</Pass>
              <Logontype>1</Logontype>
              <PasvMode>MODE_ACTIVE</PasvMode>
              <Name>Example</Name>
              <RemoteDir>1 0 4 home 5 alice</RemoteDir>
              <LocalDir>C:\www</LocalDir>
              <SyncBrowsing>1</SyncBrowsing>
            </Server>
            <Folder expanded="1">Clients
              <Server>
                <Host>sftp.client.com</Host>
                <Port>2222</Port>
                <Protocol>1</Protocol>
                <User>bob</User>
                <Logontype>5</Logontype>
                <Keyfile>C:\keys\bob.ppk</Keyfile>
                <Name>Client SFTP</Name>
              </Server>
              <Folder>Archive
                <Server>
                  <Host>old.client.com</Host>
                  <Protocol>3</Protocol>
                  <Logontype>0</Logontype>
                  <Name>Old</Name>
                </Server>
              </Folder>
            </Folder>
          </Servers>
        </FileZilla3>
        """;

    [Fact]
    public void ImportsServersAndFolders()
    {
        var sites = FileZillaImporter.Import(Xml);
        Assert.Equal(3, sites.Count);

        var example = sites[0];
        Assert.Equal("Example", example.Name);
        Assert.Equal("ftp.example.com", example.Host);
        Assert.Equal(RemoteProtocol.FtpsExplicit, example.Protocol);
        Assert.Equal("alice", example.Username);
        Assert.Equal("secret", example.Password);
        Assert.Equal(DataConnectionMode.Active, example.DataConnectionMode);
        Assert.Equal("/home/alice", example.InitialRemoteDirectory);
        Assert.Equal(@"C:\www", example.InitialLocalDirectory);
        Assert.True(example.SynchronizedBrowsing);
        Assert.Null(example.Folder);

        var client = sites[1];
        Assert.Equal(RemoteProtocol.Sftp, client.Protocol);
        Assert.Equal(2222, client.Port);
        Assert.Equal(LogonType.KeyFile, client.LogonType);
        Assert.Equal(@"C:\keys\bob.ppk", client.PrivateKeyPath);
        Assert.Equal("Clients", client.Folder);

        var old = sites[2];
        Assert.Equal(RemoteProtocol.FtpsImplicit, old.Protocol);
        Assert.Equal(LogonType.Anonymous, old.LogonType);
        Assert.Equal("Clients/Archive", old.Folder);
    }

    [Theory]
    [InlineData("1 0 4 home 4 user", "/home/user")]
    [InlineData("1 0 11 with spaces 3 dir", "/with spaces/dir")]
    [InlineData("1 0", "/")]
    [InlineData("", null)]
    [InlineData("nonsense", null)]
    public void ParseRemoteDir(string input, string? expected) => Assert.Equal(expected, FileZillaImporter.ParseRemoteDir(input));
}

public class KnownHostsTests
{
    private static ServerIdentity Identity(string fingerprint, bool system = false) =>
        new("Host.Example.com", 22, ServerIdentityKind.SshHostKey, fingerprint, "ssh-ed25519", "details", system);

    [Fact]
    public async Task TrustOnFirstUse_DetectsChanges()
    {
        using var temp = new TempDirectory();
        var store = new KnownHostsStore(temp.Combine("known.json"));
        Assert.Equal(HostTrustStatus.Unknown, store.Check(Identity("AA")));

        store.Trust(Identity("AA"));
        Assert.Equal(HostTrustStatus.Trusted, store.Check(Identity("aa")));
        Assert.Equal(HostTrustStatus.Changed, store.Check(Identity("BB")));

        await store.SaveAsync(TestContext.Current.CancellationToken);
        var reloaded = new KnownHostsStore(store.FilePath);
        await reloaded.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HostTrustStatus.Trusted, reloaded.Check(Identity("AA")));
    }

    [Fact]
    public void Verifier_PromptsOnlyWhenNeeded()
    {
        using var temp = new TempDirectory();
        var store = new KnownHostsStore(temp.Combine("known.json"));
        var prompts = new List<HostTrustStatus>();
        var answer = HostPromptResult.TrustAlways;
        var verifier = new KnownHostsVerifier(store, (_, status) =>
        {
            prompts.Add(status);
            return answer;
        });

        Assert.True(verifier.Verify(Identity("AA")));
        Assert.True(verifier.Verify(Identity("AA"))); // remembered, no prompt
        answer = HostPromptResult.Reject;
        Assert.False(verifier.Verify(Identity("BB")));
        Assert.Equal([HostTrustStatus.Unknown, HostTrustStatus.Changed], prompts);

        // A TLS certificate that Windows trusts is accepted without prompting.
        var tls = new ServerIdentity("h", 21, ServerIdentityKind.TlsCertificate, "CC", "RSA", "", TrustedBySystem: true);
        Assert.True(verifier.Verify(tls));
        Assert.Equal(2, prompts.Count);

        // The rejected key is remembered for the session; it is not asked about again.
        Assert.False(verifier.Verify(Identity("BB")));
        Assert.Equal(2, prompts.Count);
    }

    [Fact]
    public async Task Verifier_TrustOnce_IsRememberedForSession_AndPromptsAreSerialized()
    {
        using var temp = new TempDirectory();
        var store = new KnownHostsStore(temp.Combine("known.json"));
        var prompts = 0;
        var verifier = new KnownHostsVerifier(store, (_, _) =>
        {
            Interlocked.Increment(ref prompts);
            Thread.Sleep(50);
            return HostPromptResult.TrustOnce;
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => verifier.Verify(Identity("AA")))));
        Assert.All(results, Assert.True);
        Assert.Equal(1, prompts);
        Assert.Equal(HostTrustStatus.Unknown, store.Check(Identity("AA"))); // not persisted
    }
}

public class AppSettingsTests
{
    [Fact]
    public async Task SaveLoad_AndQuickConnectHistory()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("settings.json");
        var settings = new AppSettings { MaxConcurrentTransfers = 8, UploadLimitKBps = 100 };
        for (var i = 0; i < 20; i++)
        {
            settings.AddQuickConnect($"host{i}");
        }

        settings.AddQuickConnect("HOST5");
        await settings.SaveAsync(path);

        var loaded = await AppSettings.LoadAsync(path);
        Assert.Equal(8, loaded.MaxConcurrentTransfers);
        Assert.Equal(15, loaded.QuickConnectHistory.Count);
        Assert.Equal("HOST5", loaded.QuickConnectHistory[0]);
        Assert.Single(loaded.QuickConnectHistory, h => h.Equals("host5", StringComparison.OrdinalIgnoreCase));

        var options = loaded.ToTransferOptions();
        Assert.Equal(8, options.MaxConcurrency);
        Assert.Equal(100 * 1024, options.UploadLimitBytesPerSecond);
    }

    [Fact]
    public async Task CorruptFile_ReturnsDefaults()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("settings.json");
        await File.WriteAllTextAsync(path, "{ not json", Encoding.UTF8, TestContext.Current.CancellationToken);
        var loaded = await AppSettings.LoadAsync(path);
        Assert.Equal(4, loaded.MaxConcurrentTransfers);
    }
}
