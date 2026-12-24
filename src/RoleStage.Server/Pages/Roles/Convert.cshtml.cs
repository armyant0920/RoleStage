using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

/// <summary>
/// 匯入對話（成品的 openConv）：貼上或選一個文字檔，AI 辨識發言者、推斷每個人的設定；
/// 角色庫裡已有的人可以把新的對話內容整合進去。也可以選角色包，逐一決定新建、整合、覆蓋或略過（openPkg）。
/// 角色庫頁貼上或選檔後送到這裡，直接開始分析。
/// 「場次」頁匯入角色包（?pending=），或匯入名字和角色庫相符的場景檔（?scene=）時也轉到這裡，先逐一決定每個角色怎麼處理。
/// </summary>
public class ConvertModel(RoleStageDb db, PendingImports store) : PageModel
{
    public string BootJson = "{}";
    public const int MaxChars = 200_000;

    public async Task OnGetAsync(string? pending, string? scene, int? suggestion)
    {
        if (suggestion is int sid)
        {
            // 代答的學習建議：已經分析好，直接進確認畫面
            var s = await db.RelaySuggestions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sid);
            if (s == null || s.Status != RelaySuggestionStatus.New) { await BootAsync(null, false, err: "這個學習建議已經處理過或不存在，請回「代答」頁看看。"); return; }
            await BootAsync(s.Text, false, preset: new { id = s.Id, raw = s.Raw, summary = s.Summary, createdAt = s.CreatedAt });
            return;
        }
        if (!string.IsNullOrEmpty(scene))
        {
            var json = store.Get(scene);
            if (json == null) { await BootAsync(null, false, err: Expired); return; }
            var j = StageExport.ParseBackup(json);
            var keep = new[] { "id", "name", "aliases", "tier", "color", "persona", "skills", "style", "memory", "tags" };
            var roles = new System.Text.Json.Nodes.JsonArray((j["roles"] as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>()
                .Select(x => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject(keep.Where(x.ContainsKey).Select(k => KeyValuePair.Create(k, x[k]?.DeepClone())))).ToArray());
            var rooms = (j["rooms"] as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>().Select(x => x["name"]?.ToString() ?? "").ToList();
            await BootAsync(null, false, sceneBoot: new { token = scene, rooms, roles });
            return;
        }
        if (!string.IsNullOrEmpty(pending))
        {
            var text = store.Get(pending);
            await BootAsync(text, text != null, err: text == null ? Expired : null);
            return;
        }
        await BootAsync(null, false);
    }

    private const string Expired = "匯入的內容已經過期（超過一小時或伺服器重新啟動過），請到「場次」頁重新匯入。";

    public async Task OnPostAsync(string? text, IFormFile? file)
    {
        if (file is { Length: > 0 } && file.Length <= 20_000_000) text = await TextFiles.ReadAsync(file, HttpContext.RequestAborted);
        text = (text ?? "").Length > MaxChars ? text![..MaxChars] : text ?? "";
        await BootAsync(text, text.Trim().Length > 0);
    }

    private async Task BootAsync(string? text, bool autostart, string? err = null, object? sceneBoot = null, object? preset = null)
    {
        var tagNames = await db.Tags.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name);
        var roles = (await db.Roles.AsNoTracking().Include(r => r.Tags).OrderBy(r => r.Name).ToListAsync())
            .Select(r => new { r.Id, r.Key, r.Name, r.Color, r.Persona, r.Skills, r.Style, r.Memory, aliases = r.AliasList().ToArray(), tags = r.Tags.Select(t => tagNames.GetValueOrDefault(t.TagId, "")).Where(n => n.Length > 0).Order().ToArray() });
        BootJson = JsonSerializer.Serialize(new { roles, colors = RoleLibrary.Colors, text = text ?? "", autostart, err, scene = sceneBoot, preset }, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Replace("<", "\\u003c");
    }
}
