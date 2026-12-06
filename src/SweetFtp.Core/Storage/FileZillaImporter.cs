using System.Globalization;
using System.Text;
using System.Xml.Linq;
using SweetFtp.Core.Models;

namespace SweetFtp.Core.Storage;

/// <summary>Imports sites from a FileZilla <c>sitemanager.xml</c> export.</summary>
public static class FileZillaImporter
{
    public static string DefaultSiteManagerPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileZilla", "sitemanager.xml");

    public static IReadOnlyList<SiteProfile> ImportFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Import(XDocument.Load(stream));
    }

    public static IReadOnlyList<SiteProfile> Import(string xml) => Import(XDocument.Parse(xml));

    public static IReadOnlyList<SiteProfile> Import(XDocument document)
    {
        var result = new List<SiteProfile>();
        var servers = document.Root?.Element("Servers");
        if (servers is not null)
        {
            Walk(servers, null, result);
        }

        return result;
    }

    private static void Walk(XElement container, string? folder, List<SiteProfile> result)
    {
        foreach (var element in container.Elements())
        {
            if (element.Name.LocalName == "Folder")
            {
                var name = element.Nodes().OfType<XText>().Select(t => t.Value.Trim()).FirstOrDefault(t => t.Length > 0) ?? "Imported";
                Walk(element, folder is null ? name : folder + "/" + name, result);
            }
            else if (element.Name.LocalName == "Server")
            {
                result.Add(ParseServer(element, folder));
            }
        }
    }

    private static SiteProfile ParseServer(XElement server, string? folder)
    {
        string? Value(string name) => server.Element(name)?.Value;

        var protocolCode = int.TryParse(Value("Protocol"), CultureInfo.InvariantCulture, out var p) ? p : 0;
        var protocol = protocolCode switch
        {
            1 => RemoteProtocol.Sftp,
            3 => RemoteProtocol.FtpsImplicit,
            4 => RemoteProtocol.FtpsExplicit,
            6 => RemoteProtocol.Ftp, // "insecure FTP"
            _ => RemoteProtocol.FtpsExplicit, // 0 = "use explicit FTP over TLS if available"
        };

        var logon = int.TryParse(Value("Logontype"), CultureInfo.InvariantCulture, out var l) ? l : 1;
        var site = new SiteProfile
        {
            Name = NonEmpty(Value("Name"))
                   ?? server.Nodes().OfType<XText>().Select(t => t.Value.Trim()).FirstOrDefault(t => t.Length > 0)
                   ?? NonEmpty(Value("Host")) ?? "Imported site",
            Folder = folder,
            Host = Value("Host") ?? string.Empty,
            Port = int.TryParse(Value("Port"), CultureInfo.InvariantCulture, out var port) ? port : 0,
            Protocol = protocol,
            Username = Value("User") ?? string.Empty,
            LogonType = logon switch
            {
                0 => LogonType.Anonymous,
                2 or 3 => LogonType.AskForPassword,
                5 => LogonType.KeyFile,
                _ => LogonType.Normal,
            },
            PrivateKeyPath = string.IsNullOrWhiteSpace(Value("Keyfile")) ? null : Value("Keyfile"),
            DataConnectionMode = Value("PasvMode") == "MODE_ACTIVE" ? DataConnectionMode.Active : DataConnectionMode.Passive,
            Encoding = Value("EncodingType") == "Custom" && !string.IsNullOrWhiteSpace(Value("CustomEncoding")) ? Value("CustomEncoding")! : "UTF-8",
            InitialRemoteDirectory = ParseRemoteDir(Value("RemoteDir")),
            InitialLocalDirectory = string.IsNullOrWhiteSpace(Value("LocalDir")) ? null : Value("LocalDir"),
            Notes = string.IsNullOrWhiteSpace(Value("Comments")) ? null : Value("Comments"),
            SynchronizedBrowsing = Value("SyncBrowsing") == "1",
        };

        var pass = server.Element("Pass");
        if (pass is not null && !string.IsNullOrEmpty(pass.Value))
        {
            var encoding = pass.Attribute("encoding")?.Value;
            if (string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    site.Password = Encoding.UTF8.GetString(Convert.FromBase64String(pass.Value));
                }
                catch (FormatException)
                {
                    site.Password = null;
                }
            }
            else if (encoding is null || encoding.Length == 0 || string.Equals(encoding, "plain", StringComparison.OrdinalIgnoreCase))
            {
                site.Password = pass.Value;
            }

            // "crypt" (master password protected) cannot be decrypted here.
        }

        return site;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Decodes FileZilla's serialized server path, e.g. <c>"1 0 4 home 4 user"</c> → <c>/home/user</c>.
    /// Format: type, prefix-length, [prefix], then repeated "length segment" pairs.
    /// </summary>
    internal static string? ParseRemoteDir(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var pos = 0;
        if (!TryReadNumber(value, ref pos, out _))
        {
            return null; // server type
        }

        if (!TryReadNumber(value, ref pos, out var prefixLength))
        {
            return null;
        }

        if (prefixLength > 0)
        {
            if (pos + prefixLength > value.Length)
            {
                return null;
            }

            pos += prefixLength;
            SkipSpace(value, ref pos);
        }

        var segments = new List<string>();
        while (pos < value.Length)
        {
            if (!TryReadNumber(value, ref pos, out var length) || pos + length > value.Length)
            {
                break;
            }

            segments.Add(value.Substring(pos, length));
            pos += length;
            SkipSpace(value, ref pos);
        }

        return "/" + string.Join('/', segments);
    }

    private static bool TryReadNumber(string s, ref int pos, out int number)
    {
        var start = pos;
        while (pos < s.Length && char.IsAsciiDigit(s[pos]))
        {
            pos++;
        }

        if (pos == start || !int.TryParse(s.AsSpan(start, pos - start), CultureInfo.InvariantCulture, out number))
        {
            number = 0;
            return false;
        }

        SkipSpace(s, ref pos);
        return true;
    }

    private static void SkipSpace(string s, ref int pos)
    {
        if (pos < s.Length && s[pos] == ' ')
        {
            pos++;
        }
    }
}
