using System.Text;

namespace RoleStage.Server.Infrastructure;

/// <summary>讀使用者上傳的文字檔：先當 UTF-8，不是的話改用 Big5（台灣 Windows 記事本的舊預設）。</summary>
public static class TextFiles
{
    private static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);

    static TextFiles() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try { return Utf8Strict.GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(950).GetString(bytes); }
    }

    public static async Task<string> ReadAsync(IFormFile file, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return Decode(ms.ToArray());
    }
}
