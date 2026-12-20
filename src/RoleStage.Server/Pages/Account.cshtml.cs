using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Pages;

public class AccountModel(RoleStageDb db, TimeProvider time) : PageModel
{
    public string? Error { get; set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(string current, string @new, string confirm)
    {
        var id = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == id);
        var h = new PasswordHasher<AdminUser>();
        if (u == null || h.VerifyHashedPassword(u, u.PasswordHash, current ?? "") == PasswordVerificationResult.Failed) { Error = "目前的密碼不正確"; return Page(); }
        if ((@new ?? "").Length < 8) { Error = "新密碼至少 8 個字元"; return Page(); }
        if (@new != confirm) { Error = "兩次輸入的新密碼不一樣"; return Page(); }
        u.PasswordHash = h.HashPassword(u, @new!);
        await db.SaveChangesAsync();
        TempData["Flash"] = "密碼已變更";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAddAsync(string newUser, string newUserPassword)
    {
        var name = (newUser ?? "").Trim();
        if (name.Length is < 2 or > 64) { Error = "帳號需為 2 到 64 個字元"; return Page(); }
        if ((newUserPassword ?? "").Length < 8) { Error = "密碼至少 8 個字元"; return Page(); }
        var norm = name.ToUpperInvariant();
        if (await db.AdminUsers.AnyAsync(x => x.NormalizedUserName == norm)) { Error = "已經有這個帳號"; return Page(); }
        var u = new AdminUser { UserName = name, NormalizedUserName = norm, CreatedAt = time.GetUtcNow().UtcDateTime };
        u.PasswordHash = new PasswordHasher<AdminUser>().HashPassword(u, newUserPassword!);
        db.AdminUsers.Add(u);
        await db.SaveChangesAsync();
        TempData["Flash"] = "已新增管理員 " + name;
        return RedirectToPage();
    }
}
