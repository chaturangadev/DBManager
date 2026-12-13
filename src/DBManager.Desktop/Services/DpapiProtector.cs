using System.Security.Cryptography;
using System.Text;
using DBManager.Core;

namespace DBManager.Desktop.Services;

/// <summary>Encrypts secrets with Windows DPAPI. Only the same Windows user on the same PC can read them back.</summary>
public sealed class DpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DBManager.v1.entropy");

    public string? Protect(string? plainText) => string.IsNullOrEmpty(plainText) ? null
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser));

    public string? Unprotect(string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedText), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
