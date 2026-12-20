using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;

namespace RoleStage.Server.Pages.Logs;

/// <summary>管理員，或該場的主持人可以看。</summary>
public class DetailModel(RoleStageDb db) : PageModel
{
    public PromptLog Log = null!;
    public string? RoleName;
    public List<PromptLog> Round = [];

    public async Task<IActionResult> OnGetAsync(long id)
    {
        var l = await db.PromptLogs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (l == null || !(User.IsAdmin() || (l.StageId is int s && User.CanHost(s))))
            return User.Identity?.IsAuthenticated == true ? NotFound() : Redirect("/login");
        Log = l;
        if (l.RoleId != null) RoleName = await db.Roles.Where(r => r.Id == l.RoleId).Select(r => r.Name).FirstOrDefaultAsync();
        if (l.RoundId != null) Round = await db.PromptLogs.AsNoTracking().Where(x => x.RoundId == l.RoundId).OrderBy(x => x.Id).ToListAsync();
        return Page();
    }
}
