using FluentFTP;
using FluentFTP.Helpers;
using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;

namespace SweetFtp.Tests;

public class FtpRemoteClientTests
{
    private static AsyncFtpClient CreateClient() =>
        new("ftp.example.test", "user", "pass", 21, FtpRemoteClient.CreateConfig(new SiteProfile { Host = "ftp.example.test" }));

    [Theory]
    [InlineData("/Media/Videos/This Time A Beautiful Woman ... THE4 - today.mp4")]
    [InlineData("/Media/Videos/Clip..final.mp4")]
    [InlineData("/docs/100%25 done.txt")]
    [InlineData("/docs/report%20draft.txt")]
    [InlineData("/family/👨‍👩‍👧 holiday.jpg")]
    public void Sanitizer_KeepsRealFileNamesIntact(string path)
    {
        using var client = CreateClient();

        Assert.Equal(path, SanitizerModule.SanitizePath(client, path));
    }

    [Theory]
    [InlineData("/upload/a.txt\r\nDELE /important")]
    [InlineData("/upload/a.txt\nRMD /")]
    public void Sanitizer_StillBlocksCommandInjection(string path)
    {
        using var client = CreateClient();

        Assert.ThrowsAny<Exception>(() => SanitizerModule.SanitizePath(client, path));
    }
}
