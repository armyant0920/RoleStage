using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Pages.Clients;

public class IndexModel(RoleStageDb db, TimeProvider time) : PageModel
{
    public List<ApiClient> List = [];
    public string? NewKey, NewKeyFor;

    public async Task OnGetAsync() => List = await db.ApiClients.AsNoTracking().OrderBy(c => c.Name).ToListAsync();

    private static void SetKey(ApiClient c, string key)
    {
        c.KeyHash = Secrets.HashKey(key);
        c.KeyHint = "…" + key[^4..];
    }

    public async Task<IActionResult> OnPostCreateAsync(string? name, bool hostAccess)
    {
        if (string.IsNullOrWhiteSpace(name)) { TempData["FlashErr"] = "請輸入名稱"; return Redirect("/clients"); }
        var key = Secrets.NewClientKey();
        var c = new ApiClient { Name = name.Trim()[..Math.Min(64, name.Trim().Length)], HostAccess = hostAccess, CreatedAt = time.GetUtcNow().UtcDateTime };
        SetKey(c, key);
        db.ApiClients.Add(c);
        await db.SaveChangesAsync();
        NewKey = key;
        NewKeyFor = c.Name;
        await OnGetAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int id, string @do)
    {
        var c = await db.ApiClients.FirstOrDefaultAsync(x => x.Id == id);
        if (c == null) return Redirect("/clients");
        switch (@do)
        {
            case "toggle": c.IsDisabled = !c.IsDisabled; break;
            case "host": c.HostAccess = !c.HostAccess; break;
            case "approve": c.NoApprove = !c.NoApprove; break;
            case "delete": db.ApiClients.Remove(c); break;
            case "rekey":
                var key = Secrets.NewClientKey();
                SetKey(c, key);
                await db.SaveChangesAsync();
                NewKey = key;
                NewKeyFor = c.Name;
                await OnGetAsync();
                return Page();
        }
        await db.SaveChangesAsync();
        return Redirect("/clients");
    }
}
