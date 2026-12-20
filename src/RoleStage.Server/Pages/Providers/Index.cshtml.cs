using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;

namespace RoleStage.Server.Pages.Providers;

public class IndexModel(RoleStageDb db, AiService ai) : PageModel
{
    public List<AiProvider> List = [];
    public string? TestResult;
    public bool TestOk;

    public async Task OnGetAsync() => List = await db.AiProviders.AsNoTracking().OrderByDescending(p => p.IsDefault).ThenBy(p => p.Name).ToListAsync();

    public async Task<IActionResult> OnPostTestAsync(int id)
    {
        var p = await db.AiProviders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (p == null) return NotFound();
        (TestOk, TestResult) = await ai.TestAsync(p, HttpContext.RequestAborted);
        TestResult = p.Name + "：" + TestResult;
        await OnGetAsync();
        return Page();
    }
}
