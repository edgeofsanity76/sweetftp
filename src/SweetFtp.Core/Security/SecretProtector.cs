using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SweetFtp.Core.Security;

/// <summary>Encrypts secrets (passwords, passphrases) before they are written to disk.</summary>
public interface ISecretProtector
{
    string Protect(string plainText);

    string Unprotect(string protectedText);
}

/// <summary>
/// Uses Windows DPAPI (CurrentUser scope): the stored value can only be decrypted by the same
/// Windows account on the same machine.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SweetFTP/credentials/v1");

    public string Protect(string plainText)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(data);
    }

    public string Unprotect(string protectedText)
    {
        ArgumentNullException.ThrowIfNull(protectedText);
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new CryptographicException("Unrecognised protected value.");
        }

        var data = ProtectedData.Unprotect(Convert.FromBase64String(protectedText[Prefix.Length..]), Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(data);
    }
}
