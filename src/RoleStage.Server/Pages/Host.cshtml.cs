using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;

namespace RoleStage.Server.Pages;

/// <summary>主持頁：管理員，或用主持連結進來的這一場主持人。</summary>
public class HostModel(RoleStageDb db) : PageModel
{
    public int Id;
    public string StageName = "";
    public string BootJson = "{}";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<IActionResult> OnGetAsync(int id)
    {
        if (!User.CanHost(id)) return User.Identity?.IsAuthenticated == true ? NotFound() : Redirect("/login?ReturnUrl=/host/" + id);
        var s = await db.Stages.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (s == null) return NotFound();
        Id = id;
        StageName = s.Name;
        var roles = await db.Roles.AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Id, r.Name, r.Color }).ToListAsync();
        var providers = await db.AiProviders.AsNoTracking().OrderBy(p => p.Name).Select(p => new { p.Id, p.Name, p.IsDefault }).ToListAsync();
        // 放進 <script type="application/json">：把 < 轉義，避免名稱中的 </script> 結束標籤
        // 管理員可以從這裡切換到其他場次（成品的聊天室下拉選單：進行中、已散會；封存的不列）
        var others = User.IsAdmin()
            ? await db.Stages.AsNoTracking().Where(x => !x.Archived).OrderByDescending(x => x.UpdatedAt).Take(50).Select(x => new { x.Id, x.Name, open = x.Status == StageStatus.Open }).ToListAsync()
            : [];
        BootJson = JsonSerializer.Serialize(new { id, admin = User.IsAdmin(), library = roles, providers, stages = others }, JsonOpts).Replace("<", "\\u003c");
        return Page();
    }
}
