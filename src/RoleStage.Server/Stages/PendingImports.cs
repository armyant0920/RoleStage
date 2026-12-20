using Microsoft.Extensions.Caching.Memory;

namespace RoleStage.Server.Stages;

/// <summary>
/// 等使用者逐一決定角色處理方式的匯入內容（場景檔、完整備份、角色包）。放在記憶體一小時；
/// 只有權杖，內容不經過瀏覽器（完整備份可能很大，也可能含私密內容）。伺服器重新啟動就要重新匯入。
/// </summary>
public sealed class PendingImports(IMemoryCache cache)
{
    private static readonly TimeSpan Keep = TimeSpan.FromHours(1);

    public string Put(string text)
    {
        var token = Guid.NewGuid().ToString("N");
        cache.Set("import:" + token, text, Keep);
        return token;
    }

    public string? Get(string? token) => !string.IsNullOrEmpty(token) && cache.TryGetValue("import:" + token, out string? t) ? t : null;

    public void Remove(string token) => cache.Remove("import:" + token);
}
