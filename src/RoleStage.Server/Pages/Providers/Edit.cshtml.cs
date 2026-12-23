using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Pages.Providers;

public class EditModel(RoleStageDb db, Secrets secrets, AiService ai, TimeProvider time) : PageModel
{
    [BindProperty] public ProviderForm Form { get; set; } = new();
    [BindProperty] public string? Action { get; set; }
    public int? Id;
    public string? KeyHint, Error, Message;
    /// <summary>存了金鑰但這台電腦解不開。</summary>
    public bool KeyUnreadable;

    public async Task<IActionResult> OnGetAsync(int? id)
    {
        Id = id;
        if (id == null)
        {
            Form.IsDefault = !await db.AiProviders.AnyAsync();
            return Page();
        }
        var p = await db.AiProviders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (p == null) return NotFound();
        Form = ProviderForm.From(p);
        KeyHint = p.ApiKeyHint;
        KeyUnreadable = secrets.Unreadable(p.ProtectedApiKey);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id)
    {
        Id = id;
        var p = id == null ? new AiProvider { CreatedAt = time.GetUtcNow().UtcDateTime } : await db.AiProviders.FirstOrDefaultAsync(x => x.Id == id);
        if (p == null) return NotFound();
        KeyHint = p.ApiKeyHint;
        if (Action == "delete" && id != null)
        {
            db.AiProviders.Remove(p);
            await db.SaveChangesAsync();
            TempData["Flash"] = "已刪除 " + p.Name;
            return Redirect("/providers");
        }
        if (Form.Validate() is { } bad) { Error = bad; return Page(); }
        Form.ApplyTo(p, secrets);
        if (Action == "test")
        {
            // 測試用表單上的值，不儲存
            var (ok, msg) = await ai.TestAsync(p, HttpContext.RequestAborted);
            if (ok) Message = msg; else Error = msg;
            if (id != null) db.Entry(p).State = EntityState.Unchanged;
            Form.KeepTestedKey(secrets);
            return Page();
        }
        if (p.IsDefault) await db.AiProviders.Where(x => x.Id != p.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.IsDefault, false));
        if (id == null) db.AiProviders.Add(p);
        await db.SaveChangesAsync();
        TempData["Flash"] = "已儲存 " + p.Name;
        return Redirect("/providers");
    }
}
