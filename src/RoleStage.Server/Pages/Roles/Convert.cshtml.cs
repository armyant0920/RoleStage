using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

/// <summary>
/// 匯入對話（成品的 openConv）：貼上或選一個文字檔，AI 辨識發言者、推斷每個人的設定；
/// 角色庫裡已有的人可以把新的對話內容整合進去。也可以選角色包，逐一決定新建、整合、覆蓋或略過（openPkg）。
/// 角色庫頁貼上或選檔後送到這裡，直接開始分析。
/// </summary>
public class ConvertModel(RoleStageDb db) : PageModel
{
    public string BootJson = "{}";
    public const int MaxChars = 200_000;

    public Task OnGetAsync() => BootAsync(null, false);

    public async Task OnPostAsync(string? text, IFormFile? file)
    {
        if (file is { Length: > 0 } && file.Length <= 20_000_000) text = await TextFiles.ReadAsync(file, HttpContext.RequestAborted);
        text = (text ?? "").Length > MaxChars ? text![..MaxChars] : text ?? "";
        await BootAsync(text, text.Trim().Length > 0);
    }

    private async Task BootAsync(string? text, bool autostart)
    {
        var roles = (await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync())
            .Select(r => new { r.Id, r.Key, r.Name, r.Color, r.Persona, r.Skills, r.Style, r.Memory, aliases = r.AliasList().ToArray() });
        BootJson = JsonSerializer.Serialize(new { roles, colors = RoleLibrary.Colors, text = text ?? "", autostart }, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Replace("<", "\\u003c");
    }
}
