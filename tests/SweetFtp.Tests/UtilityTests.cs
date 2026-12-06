using System.Globalization;
using SweetFtp.Core.Models;
using SweetFtp.Core.Utilities;

namespace SweetFtp.Tests;

public class RemotePathTests
{
    [Theory]
    [InlineData("", "/")]
    [InlineData("/", "/")]
    [InlineData("/a//b/", "/a/b")]
    [InlineData("/a/./b/../c", "/a/c")]
    [InlineData("/..", "/")]
    [InlineData("\\win\\style", "/win/style")]
    [InlineData("rel/../x", "x")]
    public void Normalize(string input, string expected) => Assert.Equal(expected, RemotePath.Normalize(input));

    [Fact]
    public void Combine_JoinsAndNormalizes()
    {
        Assert.Equal("/home/user/file.txt", RemotePath.Combine("/home/user", "file.txt"));
        Assert.Equal("/home/user/a/b", RemotePath.Combine("/home/user/", "a", "b"));
        Assert.Equal("/abs", RemotePath.Combine("/home", "/abs"));
    }

    [Theory]
    [InlineData("/a/b/c", "/a/b", "c")]
    [InlineData("/a", "/", "a")]
    [InlineData("/", "/", "")]
    public void ParentAndName(string path, string parent, string name)
    {
        Assert.Equal(parent, RemotePath.GetParent(path));
        Assert.Equal(name, RemotePath.GetFileName(path));
    }

    [Fact]
    public void Breadcrumbs_ListsEachLevel()
    {
        var crumbs = RemotePath.Breadcrumbs("/var/www/html");
        Assert.Equal(["/", "/var", "/var/www", "/var/www/html"], crumbs.Select(c => c.Path));
    }
}

public class LocalPathHelperTests
{
    [Theory]
    [InlineData("normal.txt", "normal.txt")]
    [InlineData("a:b*c?.txt", "a_b_c_.txt")]
    [InlineData("trailing. ", "trailing")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("", "_")]
    public void SanitizeFileName(string input, string expected) => Assert.Equal(expected, LocalPathHelper.SanitizeFileName(input));

    [Fact]
    public void GetUniqueName_AppendsCounter()
    {
        var existing = new HashSet<string> { "file.txt", "file (1).txt" };
        Assert.Equal("file (2).txt", LocalPathHelper.GetUniqueName("file.txt", existing.Contains));
        Assert.Equal("other.txt", LocalPathHelper.GetUniqueName("other.txt", existing.Contains));
    }
}

public class SizeFormatterTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.00 KB")]
    [InlineData(1536, "1.50 KB")]
    [InlineData(10 * 1024 * 1024, "10.0 MB")]
    [InlineData(500L * 1024 * 1024 * 1024, "500 GB")]
    public void Format(long bytes, string expected) => Assert.Equal(expected, SizeFormatter.Format(bytes, CultureInfo.InvariantCulture));

    [Fact]
    public void FormatDuration()
    {
        Assert.Equal("01:05", SizeFormatter.FormatDuration(TimeSpan.FromSeconds(65)));
        Assert.Equal("2:00:00", SizeFormatter.FormatDuration(TimeSpan.FromHours(2)));
        Assert.Equal("—", SizeFormatter.FormatDuration(null));
    }
}

public class PermissionsTests
{
    [Theory]
    [InlineData("rwxr-xr-x", 755)]
    [InlineData("-rw-r--r--", 644)]
    [InlineData("drwx------", 700)]
    [InlineData("rwsr-xr-x", 4755)]
    [InlineData("rwxrwxrwt", 1777)]
    public void ParseSymbolic(string symbolic, int octal)
    {
        var mode = Permissions.ParseSymbolic(symbolic);
        Assert.NotNull(mode);
        Assert.Equal(octal, Permissions.ModeToOctalDigits(mode.Value));
    }

    [Theory]
    [InlineData(755, "rwxr-xr-x")]
    [InlineData(600, "rw-------")]
    [InlineData(4755, "rwsr-xr-x")]
    [InlineData(1777, "rwxrwxrwt")]
    public void ToSymbolic(int octal, string expected) => Assert.Equal(expected, Permissions.ToSymbolic(Permissions.OctalDigitsToMode(octal)));

    [Theory]
    [InlineData(null)]
    [InlineData("garbage")]
    [InlineData("rwxr-xr-q")]
    public void ParseSymbolic_Invalid(string? text) => Assert.Null(Permissions.ParseSymbolic(text));
}

public class FileFilterTests
{
    [Fact]
    public void MatchesWildcards()
    {
        var filter = new FileFilter("*.tmp; Thumbs.db, .git");
        Assert.True(filter.IsMatch("a.TMP"));
        Assert.True(filter.IsMatch("thumbs.db"));
        Assert.True(filter.IsMatch(".git"));
        Assert.False(filter.IsMatch("a.txt"));
        Assert.False(filter.IsMatch(".gitignore"));
    }

    [Fact]
    public void QuickMatch_SubstringOrWildcard()
    {
        Assert.True(FileFilter.QuickMatch("Report2024.pdf", "port"));
        Assert.True(FileFilter.QuickMatch("Report2024.pdf", "*.pdf"));
        Assert.False(FileFilter.QuickMatch("Report2024.pdf", "*.doc"));
        Assert.True(FileFilter.QuickMatch("anything", ""));
    }
}

public class DirectoryComparerTests
{
    private static readonly DateTime T = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ClassifiesEntries()
    {
        var local = new[]
        {
            new LocalItem("same.txt", "c:\\same.txt", false, 10, T),
            new LocalItem("newer.txt", "c:\\newer.txt", false, 10, T.AddHours(1)),
            new LocalItem("older.txt", "c:\\older.txt", false, 10, T.AddHours(-1)),
            new LocalItem("size.txt", "c:\\size.txt", false, 11, T),
            new LocalItem("local-only.txt", "c:\\local-only.txt", false, 1, T),
            new LocalItem("dir", "c:\\dir", true, 0, T),
        };
        var remote = new[]
        {
            new RemoteItem("same.txt", "/same.txt", RemoteItemType.File, 10, T.AddSeconds(1)),
            new RemoteItem("newer.txt", "/newer.txt", RemoteItemType.File, 10, T),
            new RemoteItem("older.txt", "/older.txt", RemoteItemType.File, 10, T),
            new RemoteItem("SIZE.txt", "/SIZE.txt", RemoteItemType.File, 12, T),
            new RemoteItem("remote-only.txt", "/remote-only.txt", RemoteItemType.File, 1, T),
            new RemoteItem("dir", "/dir", RemoteItemType.Directory, 0, null),
        };

        var result = DirectoryComparer.Compare(local, remote);

        Assert.Equal(CompareStatus.Same, result.Local["same.txt"]);
        Assert.Equal(CompareStatus.LocalNewer, result.Local["newer.txt"]);
        Assert.Equal(CompareStatus.RemoteNewer, result.Local["older.txt"]);
        Assert.Equal(CompareStatus.SizeDiffers, result.Local["size.txt"]);
        Assert.Equal(CompareStatus.OnlyLocal, result.Local["local-only.txt"]);
        Assert.Equal(CompareStatus.OnlyRemote, result.Remote["remote-only.txt"]);
        Assert.Equal(CompareStatus.Same, result.Remote["dir"]);
    }

    [Fact]
    public void IgnoresTimestampsWhenAsked()
    {
        var result = DirectoryComparer.Compare(
            [new LocalItem("a", "a", false, 5, T.AddDays(1))],
            [new RemoteItem("a", "/a", RemoteItemType.File, 5, T)],
            compareTimestamps: false);
        Assert.Equal(CompareStatus.Same, result.Local["a"]);
    }
}

public class SpeedMeterTests
{
    [Fact]
    public void ComputesSmoothedSpeed()
    {
        var meter = new SpeedMeter(smoothing: 1.0);
        meter.Sample(0, TimeSpan.Zero);
        Assert.Equal(1000, meter.Sample(1000, TimeSpan.FromSeconds(1)), 3);
        Assert.Equal(2000, meter.Sample(3000, TimeSpan.FromSeconds(2)), 3);
    }

    [Fact]
    public void EstimatesRemaining()
    {
        Assert.Equal(TimeSpan.FromSeconds(9), SpeedMeter.EstimateRemaining(1000, 100, 100));
        Assert.Null(SpeedMeter.EstimateRemaining(0, 0, 100));
        Assert.Equal(TimeSpan.Zero, SpeedMeter.EstimateRemaining(10, 10, 0));
    }
}

public class BandwidthLimiterTests
{
    [Fact]
    public async Task Unlimited_DoesNotWait()
    {
        var limiter = new BandwidthLimiter(0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            await limiter.WaitAsync(1_000_000, TestContext.Current.CancellationToken);
        }

        Assert.True(sw.ElapsedMilliseconds < 500);
    }

    [Fact]
    public async Task Limited_ThrottlesThroughput()
    {
        var limiter = new BandwidthLimiter(100_000); // 100 KB/s
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
        {
            await limiter.WaitAsync(10_000, TestContext.Current.CancellationToken); // 50 KB total
        }

        // Starting from an empty bucket, 50 KB at 100 KB/s takes roughly 0.5 s.
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.3, 3);
    }
}

public class SiteProfileTests
{
    [Theory]
    [InlineData("example.com", RemoteProtocol.FtpsExplicit, "example.com", 21)]
    [InlineData("sftp://bob@host.local:2222/var/www", RemoteProtocol.Sftp, "host.local", 2222)]
    [InlineData("ftps://secure.example.com", RemoteProtocol.FtpsImplicit, "secure.example.com", 990)]
    [InlineData("ftp://plain.example.com", RemoteProtocol.Ftp, "plain.example.com", 21)]
    public void FromAddress(string address, RemoteProtocol protocol, string host, int port)
    {
        var site = SiteProfile.FromAddress(address);
        Assert.Equal(protocol, site.Protocol);
        Assert.Equal(host, site.Host);
        Assert.Equal(port, site.EffectivePort);
    }

    [Fact]
    public void FromAddress_ParsesCredentialsAndPath()
    {
        var site = SiteProfile.FromAddress("sftp://bob:p%40ss@host:22/var/www");
        Assert.Equal("bob", site.Username);
        Assert.Equal("p@ss", site.Password);
        Assert.Equal("/var/www", site.InitialRemoteDirectory);
    }

    [Fact]
    public void Anonymous_UsesAnonymousCredentials()
    {
        var site = new SiteProfile { LogonType = LogonType.Anonymous, Username = "ignored" };
        Assert.Equal("anonymous", site.EffectiveUsername);
        Assert.False(string.IsNullOrEmpty(site.EffectivePassword));
    }

    [Fact]
    public void Clone_KeepsIdAndSecrets()
    {
        var site = new SiteProfile { Name = "x", Password = "secret" };
        var clone = site.Clone();
        Assert.Equal(site.Id, clone.Id);
        Assert.Equal("secret", clone.Password);
        clone.Name = "y";
        Assert.Equal("x", site.Name);
    }
}
