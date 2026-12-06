using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Security;
using SweetFtp.Core.Storage;
using SweetFtp.Core.Transfers;

namespace SweetFtp.App.Services;

/// <summary>Application-wide singletons.</summary>
public static class AppServices
{
    private static Func<ServerIdentity, HostTrustStatus, HostPromptResult>? _hostPrompt;

    public static AppSettings Settings { get; private set; } = new();

    public static SiteStore Sites { get; private set; } = null!;

    public static KnownHostsStore KnownHosts { get; private set; } = null!;

    public static KnownHostsVerifier Verifier { get; private set; } = null!;

    public static IRemoteClientFactory ClientFactory { get; private set; } = null!;

    public static RemoteEditManager RemoteEdits { get; } = new();

    public static async Task InitializeAsync()
    {
        Settings = await AppSettings.LoadAsync();

        Sites = new SiteStore(SiteStore.DefaultPath, new DpapiSecretProtector());
        try
        {
            await Sites.LoadAsync();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }

        KnownHosts = new KnownHostsStore(KnownHostsStore.DefaultPath);
        try
        {
            await KnownHosts.LoadAsync();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }

        // The prompt is wired up by the main window once it exists.
        Verifier = new KnownHostsVerifier(KnownHosts, (identity, status) => _hostPrompt?.Invoke(identity, status) ?? HostPromptResult.Reject);
        ClientFactory = new RemoteClientFactory(Verifier);
    }

    public static void SetHostPrompt(Func<ServerIdentity, HostTrustStatus, HostPromptResult> prompt) => _hostPrompt = prompt;

    public static Task SaveSettingsAsync() => Settings.SaveAsync();
}
