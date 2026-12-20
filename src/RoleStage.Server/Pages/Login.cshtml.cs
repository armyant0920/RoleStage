using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;

namespace RoleStage.Server.Pages;

public class LoginModel(RoleStageDb db, TimeProvider time) : PageModel
{
    [BindProperty] public string UserName { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    public string? Error { get; set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync()
    {
        var norm = UserName.Trim().ToUpperInvariant();
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.NormalizedUserName == norm);
        if (u == null || new PasswordHasher<AdminUser>().VerifyHashedPassword(u, u.PasswordHash, Password) == PasswordVerificationResult.Failed)
        {
            Error = "帳號或密碼不正確";
            return Page();
        }
        u.LastLoginAt = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        await SignInAdminAsync(HttpContext, u);
        return LocalRedirect(Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : "/");
    }

    public async Task<IActionResult> OnPostLogoutAsync()
    {
        await HttpContext.SignOutAsync(AuthNames.Cookie);
        return Redirect("/login");
    }

    public static Task SignInAdminAsync(HttpContext ctx, AdminUser u)
    {
        var id = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, u.UserName),
            new Claim(ClaimTypes.NameIdentifier, u.Id.ToString()),
            new Claim(ClaimTypes.Role, AuthNames.AdminRole),
        ], AuthNames.Cookie);
        return ctx.SignInAsync(AuthNames.Cookie, new ClaimsPrincipal(id));
    }
}
