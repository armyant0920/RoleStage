using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Server.Auth;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Pages;

/// <summary>登入的第二步：手機驗證器 App 上的 6 位數驗證碼，或一個備用碼。失敗也算進帳號的連續失敗次數。</summary>
public class Login2faModel(RoleStageDb db, LoginGuard guard, SecurityLog log, Secrets secrets, IDataProtectionProvider dp, TimeProvider time) : PageModel
{
    [BindProperty] public string? Code { get; set; }
    public string? Error { get; set; }
    public string UserName = "";

    private async Task<(RoleStage.Data.Entities.AdminUser? U, string ReturnUrl)> PendingAsync()
    {
        if (!Request.Cookies.TryGetValue(LoginModel.PendingCookie, out var raw)) return (null, "/");
        string payload;
        try { payload = LoginModel.Protector(dp).Unprotect(raw); } catch (Exception) { return (null, "/"); }
        var p = payload.Split('|', 4);
        if (p.Length != 4 || !int.TryParse(p[0], out var id) || !int.TryParse(p[1], out var sv) || !long.TryParse(p[2], out var exp) || exp < time.GetUtcNow().UtcDateTime.Ticks) return (null, "/");
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == id);
        return u == null || u.SessionVersion != sv || !u.TotpEnabled ? (null, "/") : (u, p[3]);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        var (u, _) = await PendingAsync();
        if (u == null) return Redirect("/login");
        UserName = u.UserName;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var (u, back) = await PendingAsync();
        if (u == null) return Redirect("/login");
        UserName = u.UserName;
        var now = time.GetUtcNow().UtcDateTime;
        if (guard.Blocked(HttpContext) || u.LockedUntil > now)
        {
            Error = "失敗太多次，暫時不能登入，請 15 分鐘後再試";
            return Page();
        }
        var secret = secrets.Unprotect(u.TotpSecret);
        var step = secret == null ? null : Totp.Verify(secret, Code, time.GetUtcNow(), u.TotpLastStep);
        var how = "";
        if (step is long s) { u.TotpLastStep = s; how = "（兩步驟驗證）"; }
        else if (RecoveryCodes.Use(u, Code))
        {
            how = "（備用碼，還剩 " + RecoveryCodes.Count(u) + " 個）";
            await log.AddAsync("recovery-used", u.UserName, HttpContext, "還剩 " + RecoveryCodes.Count(u) + " 個");
        }
        else
        {
            Error = secret == null ? "兩步驟驗證的金鑰在這台電腦上解不開：用備用碼登入，或在這台電腦用命令列解除（見說明）" : "驗證碼不正確（或已經用過）";
            await LoginModel.FailAsync(db, guard, log, HttpContext, u, u.UserName, "驗證碼不正確", now, "2fa-failed");
            return Page();
        }
        Response.Cookies.Delete(LoginModel.PendingCookie);
        await LoginModel.SucceedAsync(db, guard, log, HttpContext, u, now, how);
        return LocalRedirect(Url.IsLocalUrl(back) ? back : "/");
    }
}
