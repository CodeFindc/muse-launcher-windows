using System.Security.Cryptography;
using System.Text;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>基于 Windows DPAPI (CurrentUser) 的本机用户级凭据加密实现（对应 Android Keystore ProxyCrypto）。</summary>
internal sealed class DpapiSecretProtector : ISecretProtector
{
    private const string Prefix = "DPAPI1:";
    private readonly byte[] entropy;

    public DpapiSecretProtector(string purpose)
    {
        entropy = Encoding.UTF8.GetBytes("MuseLauncher.DPAPI." + purpose);
    }

    public string? Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[]? enc = null;
        try
        {
            enc = ProtectedData.Protect(plainBytes, entropy, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(enc);
        }
        catch
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            if (enc != null) CryptographicOperations.ZeroMemory(enc);
        }
    }

    public string? Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return "";
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        byte[]? enc = null;
        byte[]? plain = null;
        try
        {
            enc = Convert.FromBase64String(protectedText[Prefix.Length..]);
            plain = ProtectedData.Unprotect(enc, entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (enc != null) CryptographicOperations.ZeroMemory(enc);
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
        }
    }
}
