using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;

namespace RoleStage.Server.Pages;

/// <summary>
/// 管理員登入。防護：同一個來源失敗太多次先擋一陣子；帳號連續失敗 5 次鎖 15 分鐘；開了兩步驟驗證時，密碼對了還要輸入手機上的驗證碼（/login/2fa）。
/// 每次成功、失敗、鎖定都記在安全紀錄。
/// </summary>
public class LoginModel(RoleStageDb db, LoginGuard guard, SecurityLog log, IDataProtectionProvider dp, TimeProvider time) : PageModel
{
    public const string PendingCookie = "rolestage-2fa";
    public const string SessionClaim = "rs:sv";

    [BindProperty] public string UserName { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    public string? Error { get; set; }

    public void OnGet() { }

    public static IDataProtector Protector(IDataProtectionProvider dp) => dp.CreateProtector("RoleStage.Login2fa");

    public async Task<IActionResult> OnPostAsync()
    {
        var now = time.GetUtcNow().UtcDateTime;
        var norm = UserName.Trim().ToUpperInvariant();
        if (guard.Blocked(HttpContext))
        {
            Error = "這個來源嘗試登入失敗太多次，請 15 分鐘後再試";
            await log.AddAsync("login-failed", UserName.Trim(), HttpContext, "來源暫時擋下");
            return Page();
        }
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.NormalizedUserName == norm);
        if (u?.LockedUntil is DateTime until && until > now)
        {
            Error = "這個帳號連續登入失敗太多次，暫時鎖住，請 " + Math.Ceiling((until - now).TotalMinutes) + " 分鐘後再試";
            guard.Fail(HttpContext);
            await log.AddAsync("login-failed", UserName.Trim(), HttpContext, "帳號鎖住中");
            return Page();
        }
        if (u == null || new PasswordHasher<AdminUser>().VerifyHashedPassword(u, u.PasswordHash, Password) == PasswordVerificationResult.Failed)
        {
            Error = "帳號或密碼不正確";
            await FailAsync(db, guard, log, HttpContext, u, UserName.Trim(), "密碼不正確", now);
            return Page();
        }
        if (u.TotpEnabled)
        {
            // 密碼對了：先記在加密的暫時 Cookie（5 分鐘），到下一頁輸入驗證碼
            var payload = u.Id + "|" + u.SessionVersion + "|" + now.AddMinutes(5).Ticks + "|" + (Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : "/");
            Response.Cookies.Append(PendingCookie, Protector(dp).Protect(payload), new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, IsEssential = true, MaxAge = TimeSpan.FromMinutes(5) });
            return Redirect("/login/2fa");
        }
        await SucceedAsync(db, guard, log, HttpContext, u, now, "");
        return LocalRedirect(Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : "/");
    }

    /// <summary>登入失敗：來源與帳號各記一次；帳號連續失敗 5 次就鎖 15 分鐘。</summary>
    public static async Task FailAsync(RoleStageDb db, LoginGuard guard, SecurityLog log, HttpContext ctx, AdminUser? u, string name, string why, DateTime now, string kind = "login-failed")
    {
        guard.Fail(ctx);
        if (u != null)
        {
            u.FailedLogins++;
            if (u.FailedLogins >= LoginGuard.AccountLimit)
            {
                u.LockedUntil = now.Add(LoginGuard.AccountLock);
                u.FailedLogins = 0;
                await db.SaveChangesAsync();
                await log.AddAsync("locked", u.UserName, ctx, "連續失敗 " + LoginGuard.AccountLimit + " 次，鎖 " + LoginGuard.AccountLock.TotalMinutes + " 分鐘");
            }
            else await db.SaveChangesAsync();
        }
        await log.AddAsync(kind, name, ctx, why);
    }

    public static async Task SucceedAsync(RoleStageDb db, LoginGuard guard, SecurityLog log, HttpContext ctx, AdminUser u, DateTime now, string detail)
    {
        guard.Success(ctx);
        u.FailedLogins = 0;
        u.LockedUntil = null;
        u.LastLoginAt = now;
        await db.SaveChangesAsync();
        await SignInAdminAsync(ctx, u);
        await log.AddAsync("login", u.UserName, ctx, (detail + " " + ctx.Request.Headers.UserAgent).Trim());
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
            new Claim(SessionClaim, u.SessionVersion.ToString()),
        ], AuthNames.Cookie);
        return ctx.SignInAsync(AuthNames.Cookie, new ClaimsPrincipal(id));
    }
}
