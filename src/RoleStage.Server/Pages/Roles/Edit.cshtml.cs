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

    public async Task<IActionResult> OnGetAsync(int? id)
    {
        if (id != null)
        {
            var r = await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound();
            Role = r;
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
