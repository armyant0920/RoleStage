using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

public class IndexModel(RoleStageDb db, TimeProvider time) : PageModel
{
    public List<Role> Roles = [];
    public string? Error;

    public async Task OnGetAsync() => Roles = await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync();

    public async Task<IActionResult> OnPostExportAsync(int[] ids, bool includeMemory)
    {
        var q = db.Roles.AsNoTracking();
        if (ids.Length > 0) q = q.Where(r => ids.Contains(r.Id));
        var roles = await q.OrderBy(r => r.Name).ToListAsync();
        var json = RoleLibrary.Export(roles, includeMemory, time.GetUtcNow().UtcDateTime);
        return File(Encoding.UTF8.GetBytes(json), "application/json", $"roles-{time.GetUtcNow():yyyyMMdd-HHmm}.json");
    }
}
