using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;

namespace RoleStage.Server.Engine;

/// <summary>附圖的讀寫。圖片在瀏覽器縮成 JPEG 後上傳（成品的 shrink），伺服器只檢查格式與大小。</summary>
public static class ImageStore
{
    public const int MaxBytes = 3_000_000;
    private static readonly string[] Types = ["image/jpeg", "image/png", "image/webp", "image/gif"];

    /// <summary>解析 data:image/…;base64,… 。格式不對或太大時傳回 null。</summary>
    public static (string MediaType, byte[] Data)? ParseDataUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith("data:", StringComparison.Ordinal)) return null;
        var comma = url.IndexOf(',');
        if (comma < 0) return null;
        var head = url[5..comma];
        if (!head.EndsWith(";base64", StringComparison.Ordinal)) return null;
        var type = head[..^7];
        if (!Types.Contains(type)) return null;
        try
        {
            var data = Convert.FromBase64String(url[(comma + 1)..]);
            return data.Length is > 0 and <= MaxBytes ? (type, data) : null;
        }
        catch (FormatException) { return null; }
    }

    public static string ToDataUrl(StageImage i) => "data:" + i.MediaType + ";base64," + Convert.ToBase64String(i.Data);

    /// <summary>依順序讀出要隨附的圖片。</summary>
    public static async Task<List<AiImage>> LoadAsync(RoleStageDb db, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var rows = await db.StageImages.AsNoTracking().Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        return ids.Where(rows.ContainsKey).Select(id => new AiImage(rows[id].MediaType, Convert.ToBase64String(rows[id].Data))).ToList();
    }

    /// <summary>來源不接受圖片（400、413 或標示的錯誤碼）時，改成不帶圖再送一次。</summary>
    public static bool Rejected(AiException e) => e.Status is 400 or 413 || e.Code is "images_unavailable" or "image_rejected";
}
