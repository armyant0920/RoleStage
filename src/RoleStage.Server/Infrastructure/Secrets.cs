using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace RoleStage.Server.Infrastructure;

/// <summary>金鑰的加密存放與用戶端金鑰的產生。</summary>
public sealed class Secrets(IDataProtectionProvider dp)
{
    private readonly IDataProtector _protector = dp.CreateProtector("RoleStage.Secrets.v1");

    public string Protect(string plain) => _protector.Protect(plain);

    public string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue)) return null;
        try
        {
            return _protector.Unprotect(protectedValue);
        }
        catch (CryptographicException)
        {
            // 加密金鑰遺失（例如換了機器、刪了 data/keys）：視同沒有設定
            return null;
        }
    }

    /// <summary>只顯示末四碼。</summary>
    public static string Hint(string secret) => secret.Length <= 4 ? "****" : "…" + secret[^4..];

    public static string NewClientKey() => "rsk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static string HashKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
}
