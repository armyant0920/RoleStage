using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Pages;

/// <summary>
/// 帳號與安全：變更密碼、兩步驟驗證（手機驗證器 App，加上備用碼）、登出所有裝置、新增管理員、
/// 連線來源允許清單（整個 RoleStage 共用），以及最近的安全紀錄。
/// </summary>
public class AccountModel(RoleStageDb db, Secrets secrets, SecurityLog log, AppSettingsStore settings, TimeProvider time) : PageModel
{
    public string? Error { get; set; }
    public AdminUser? Me;
    /// <summary>設定中（還沒確認）的兩步驟驗證金鑰與網址。</summary>
    public string? PendingSecret, PendingUri;
    /// <summary>剛產生的備用碼（只顯示這一次）。</summary>
    public List<string>? NewCodes;
    public string AllowText = "";
    public List<SecurityEvent> Events = [];
    public string? MyIp;

    private int MyId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");

    private async Task LoadAsync()
    {
        Me = await db.AdminUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == MyId);
        if (Me is { TotpEnabled: false, TotpSecret: not null } && secrets.Unprotect(Me.TotpSecret) is { } s)
        {
            PendingSecret = string.Join(" ", s.Chunk(4).Select(c => new string(c)));
            PendingUri = Totp.Uri("RoleStage", Me.UserName, s);
        }
        if (TempData["NewCodes"] is string codes) NewCodes = codes.Split('\n').ToList();
        AllowText = await settings.GetAsync(NetworkGuard.Key) ?? "";
        Events = await db.SecurityEvents.AsNoTracking().OrderByDescending(e => e.Id).Take(50).ToListAsync();
        MyIp = HttpContext.Connection.RemoteIpAddress?.ToString();
    }

    public async Task OnGetAsync() => await LoadAsync();

    private async Task<IActionResult> Fail(string message)
    {
        Error = message;
        await LoadAsync();
        return Page();
    }

    /// <summary>登入版本加一（其他裝置的登入失效），再讓這個瀏覽器重新登入。</summary>
    private async Task BumpAsync(AdminUser u)
    {
        u.SessionVersion++;
        await db.SaveChangesAsync();
        await LoginModel.SignInAdminAsync(HttpContext, u);
    }

    private static bool PasswordOk(AdminUser u, string? pw) => new PasswordHasher<AdminUser>().VerifyHashedPassword(u, u.PasswordHash, pw ?? "") != PasswordVerificationResult.Failed;

    /// <summary>驗證碼（或備用碼）對不對；對的話記下用過的時間格或刪掉那個備用碼。</summary>
    private bool CodeOk(AdminUser u, string? code)
    {
        if (secrets.Unprotect(u.TotpSecret) is { } s && Totp.Verify(s, code, time.GetUtcNow(), u.TotpLastStep) is long step) { u.TotpLastStep = step; return true; }
        return RecoveryCodes.Use(u, code);
    }

    public async Task<IActionResult> OnPostAsync(string current, string @new, string confirm)
    {
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == MyId);
        var h = new PasswordHasher<AdminUser>();
        if (u == null || !PasswordOk(u, current)) return await Fail("目前的密碼不正確");
        if ((@new ?? "").Length < 8) return await Fail("新密碼至少 8 個字元");
        if (@new != confirm) return await Fail("兩次輸入的新密碼不一樣");
        u.PasswordHash = h.HashPassword(u, @new!);
        await BumpAsync(u);
        await log.AddAsync("password", u.UserName, HttpContext, "變更密碼（其他裝置的登入已失效）");
        TempData["Flash"] = "密碼已變更；其他裝置要重新登入";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTotpStartAsync()
    {
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == MyId);
        if (u == null || u.TotpEnabled) return RedirectToPage();
        u.TotpSecret = secrets.Protect(Totp.NewSecret());
        await db.SaveChangesAsync();
        return Redirect("/account#totp");
    }

    public async Task<IActionResult> OnPostTotpConfirmAsync(string? code)
    {
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == MyId);
        if (u == null || u.TotpEnabled || secrets.Unprotect(u.TotpSecret) is not { } s) return RedirectToPage();
        if (Totp.Verify(s, code, time.GetUtcNow(), u.TotpLastStep) is not long step) return await Fail("驗證碼不正確：請確認手機的時間正確，輸入 App 上目前顯示的 6 位數");
        u.TotpLastStep = step;
        u.TotpEnabled = true;
        var codes = RecoveryCodes.New();
        u.RecoveryCodes = string.Join("\n", codes.Select(RecoveryCodes.Hash));
        await BumpAsync(u);
        await log.AddAsync("2fa-on", u.UserName, HttpContext, "開啟兩步驟驗證（其他裝置的登入已失效）");
        TempData["NewCodes"] = string.Join("\n", codes);
        TempData["Flash"] = "已開啟兩步驟驗證。請把下面的備用碼抄下來或存到安全的地方";
        return Redirect("/account#totp");
    }

    public async Task<IActionResult> OnPostTotpCancelAsync()
    {
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == MyId);
        if (u is { TotpEnabled: false }) { u.TotpSecret = null; await db.SaveChangesAsync(); }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTotpDisableAsync(string? password, string? code)
    {
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == MyId);
        if (u == null || !u.TotpEnabled) return RedirectToPage();
        if (!PasswordOk(u, password)) return await Fail("密碼不正確");
        if (!CodeOk(u, code)) return await Fail("驗證碼或備用碼不正確");
        u.TotpEnabled = false;
        u.TotpSecret = null;
        u.RecoveryCodes = "";
        await BumpAsync(u);
        await log.AddAsync("2fa-off", u.UserName, HttpContext, "關閉兩步驟驗證");
        TempData["Flash"] = "已關閉兩步驟驗證";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRecoveryAsync(string? code)
    {
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == MyId);
        if (u == null || !u.TotpEnabled) return RedirectToPage();
        if (!CodeOk(u, code)) return await Fail("驗證碼不正確");
        var codes = RecoveryCodes.New();
        u.RecoveryCodes = string.Join("\n", codes.Select(RecoveryCodes.Hash));
        await db.SaveChangesAsync();
        await log.AddAsync("2fa-on", u.UserName, HttpContext, "重新產生備用碼（舊的作廢）");
        TempData["NewCodes"] = string.Join("\n", codes);
        TempData["Flash"] = "已重新產生備用碼，舊的全部作廢";
        return Redirect("/account#totp");
    }

    public async Task<IActionResult> OnPostLogoutAllAsync()
    {
        var u = await db.AdminUsers.FirstOrDefaultAsync(x => x.Id == MyId);
        if (u == null) return RedirectToPage();
        await BumpAsync(u);
        await log.AddAsync("logout-all", u.UserName, HttpContext, "登出所有其他裝置");
        TempData["Flash"] = "其他裝置的登入都已失效（這個瀏覽器保持登入）";
        return RedirectToPage();
    }

    /// <summary>連線來源允許清單：存之前確認不會把現在這個連線擋在外面。</summary>
    public async Task<IActionResult> OnPostAllowAsync(string? allow)
    {
        var list = NetworkGuard.Parse(allow, out var errors);
        if (errors.Count > 0) return await Fail("看不懂這幾行（要寫 IP 或網段，例如 100.64.0.0/10）：" + string.Join("、", errors));
        var ip = HttpContext.Connection.RemoteIpAddress;
        if (list.Count > 0 && ip != null && !System.Net.IPAddress.IsLoopback(ip) && !(ip.IsIPv4MappedToIPv6 && System.Net.IPAddress.IsLoopback(ip.MapToIPv4())) && !NetworkGuard.Contains(list, ip))
            return await Fail("你現在的連線來源 " + ip + " 不在清單裡，存了會把自己擋在外面：請把它加進去，或在 RoleStage 那台電腦上設定");
        await settings.SetAsync(NetworkGuard.Key, string.Join("\n", (allow ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)));
        NetworkGuard.Reset();
        await log.AddAsync("allow", User.Identity?.Name ?? "", HttpContext, list.Count == 0 ? "取消連線來源限制" : "允許清單 " + list.Count + " 項");
        TempData["Flash"] = list.Count == 0 ? "已取消連線來源限制" : "已儲存允許清單（本機一律允許）";
        return Redirect("/account#allow");
    }

    public async Task<IActionResult> OnPostAddAsync(string newUser, string newUserPassword)
    {
        var name = (newUser ?? "").Trim();
        if (name.Length is < 2 or > 64) return await Fail("帳號需為 2 到 64 個字元");
        if ((newUserPassword ?? "").Length < 8) return await Fail("密碼至少 8 個字元");
        var norm = name.ToUpperInvariant();
        if (await db.AdminUsers.AnyAsync(x => x.NormalizedUserName == norm)) return await Fail("已經有這個帳號");
        var u = new AdminUser { UserName = name, NormalizedUserName = norm, CreatedAt = time.GetUtcNow().UtcDateTime };
        u.PasswordHash = new PasswordHasher<AdminUser>().HashPassword(u, newUserPassword!);
        db.AdminUsers.Add(u);
        await db.SaveChangesAsync();
        await log.AddAsync("admin-added", User.Identity?.Name ?? "", HttpContext, "新增管理員 " + name);
        TempData["Flash"] = "已新增管理員 " + name;
        return RedirectToPage();
    }

    public static string KindName(string k) => k switch
    {
        "login" => "登入", "login-failed" => "登入失敗", "locked" => "帳號鎖住", "2fa-failed" => "驗證碼錯誤", "2fa-on" => "兩步驟驗證", "2fa-off" => "關閉兩步驟驗證",
        "recovery-used" => "用了備用碼", "logout-all" => "登出所有裝置", "blocked" => "擋下連線", "approve-denied" => "擋下核准", "password" => "變更密碼",
        "allow" => "連線來源限制", "admin-added" => "新增管理員", "cli" => "命令列", _ => k,
    };
}
