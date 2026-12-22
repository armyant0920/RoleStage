using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;

namespace RoleStage.Server.Pages.Providers;

public class IndexModel(RoleStageDb db, AiService ai, RoleStage.Server.Infrastructure.Secrets secrets) : PageModel
{
    public List<AiProvider> List = [];
    /// <summary>這個來源存了金鑰，但這台電腦解不開，要重新輸入。</summary>
    public bool KeyUnreadable(AiProvider p) => secrets.Unreadable(p.ProtectedApiKey);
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
