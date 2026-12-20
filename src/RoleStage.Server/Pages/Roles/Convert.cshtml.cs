using System.Text.Json;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

/// <summary>從對話紀錄建立角色與場次；也可以選角色包，逐一決定新建、整合、覆蓋或略過（成品的 openConv、openPkg）。</summary>
public class ConvertModel(RoleStageDb db) : PageModel
{
    public string BootJson = "{}";

    public async Task OnGetAsync()
    {
        var roles = (await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync())
            .Select(r => new { r.Id, r.Key, r.Name, r.Color, r.Persona, r.Skills, r.Style, r.Memory, aliases = r.AliasList().ToArray() });
        BootJson = JsonSerializer.Serialize(new { roles, colors = RoleLibrary.Colors }, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Replace("<", "\\u003c");
    }
}
