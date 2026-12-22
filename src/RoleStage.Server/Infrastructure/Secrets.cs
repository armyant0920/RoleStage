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
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            // 加密金鑰遺失（例如換了機器、刪了 data/keys）：視同沒有設定
            return null;
        }
    }

    /// <summary>有存加密值，但這台電腦解不開（換了電腦、重新下載程式到別的資料夾、或刪了 data/keys）。</summary>
    public bool Unreadable(string? protectedValue) => !string.IsNullOrEmpty(protectedValue) && Unprotect(protectedValue) == null;

    /// <summary>解不開時給人看的說明。</summary>
    public const string UnreadableHelp = "這台電腦的加密金鑰（程式資料夾的 data/keys）和當初儲存時不同，例如換了電腦、把程式重新下載到別的資料夾，或刪了 data 資料夾";

    /// <summary>只顯示末四碼。</summary>
    public static string Hint(string secret) => secret.Length <= 4 ? "****" : "…" + secret[^4..];

    public static string NewClientKey() => "rsk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static string HashKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
}
