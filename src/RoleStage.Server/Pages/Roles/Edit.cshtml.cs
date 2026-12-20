using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

public class EditModel(RoleStageDb db, RoleLibrary lib) : PageModel
{
    [BindProperty] public Role Role { get; set; } = new();
    [BindProperty] public string? AliasText { get; set; }
    public string? Error;
    public List<RoleVersion> Versions = [];

    public async Task<IActionResult> OnGetAsync(int? id)
    {
        if (id != null)
        {
            var r = await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound();
            Role = r;
            Versions = await db.RoleVersions.Where(v => v.RoleId == r.Id).OrderByDescending(v => v.Id).ToListAsync();
        }
        else
        {
            Role.Color = RoleLibrary.Colors[await db.Roles.CountAsync() % RoleLibrary.Colors.Length];
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id)
    {
        var r = id == null ? new Role() : await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
        if (r == null) return NotFound();
        if (r.Id != 0 && RoleLibrary.VersionChanged(r, Role.Persona ?? "", Role.Skills ?? "", Role.Style ?? "", Role.Memory ?? ""))
            await lib.SnapshotAsync(r, "手動編輯前", HttpContext.RequestAborted);
        r.Name = Role.Name ?? "";
        r.Color = string.IsNullOrWhiteSpace(Role.Color) ? "#1673c9" : Role.Color.Trim();
        r.Tier = Role.Tier;
        r.Persona = Role.Persona ?? "";
        r.Skills = Role.Skills ?? "";
        r.Memory = Role.Memory ?? "";
        r.Style = Role.Style ?? "";
        r.Aliases = string.Join("\n", (AliasText ?? "").Split([',', '，', '、', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        try
        {
            await lib.SaveAsync(r, HttpContext.RequestAborted);
        }
        catch (StageException e)
        {
            Error = e.Message;
            Role = r;
            return Page();
        }
        TempData["Flash"] = "已儲存 " + r.Name;
        return Redirect("/roles");
    }

    /// <summary>還原到某一版（目前的內容先存成一版）。</summary>
    public async Task<IActionResult> OnPostRestoreAsync(int? id, long versionId)
    {
        var r = await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
        if (r == null) return NotFound();
        try
        {
            await lib.RestoreAsync(r, versionId, HttpContext.RequestAborted);
            TempData["Flash"] = "已還原 " + r.Name + "（還原前的內容也存成一版）";
        }
        catch (StageException e)
        {
            TempData["FlashErr"] = e.Message;
        }
        return Redirect("/roles/edit/" + r.Id);
    }

    public async Task<IActionResult> OnPostDeleteAsync(int? id)
    {
        var r = await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
        if (r != null)
        {
            db.Roles.Remove(r);
            await db.SaveChangesAsync();
            TempData["Flash"] = "已刪除 " + r.Name;
        }
        return Redirect("/roles");
    }
}
