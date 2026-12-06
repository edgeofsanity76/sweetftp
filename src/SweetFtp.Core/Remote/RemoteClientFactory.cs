using SweetFtp.Core.Models;

namespace SweetFtp.Core.Remote;

/// <summary>Default factory: FTP/FTPS via FluentFTP and SFTP via SSH.NET.</summary>
public sealed class RemoteClientFactory(IServerIdentityVerifier verifier) : IRemoteClientFactory
{
    public IRemoteClient Create(SiteProfile site) => site.Protocol switch
    {
        RemoteProtocol.Sftp => new SftpRemoteClient(site, verifier),
        _ => new FtpRemoteClient(site, verifier),
    };
}
