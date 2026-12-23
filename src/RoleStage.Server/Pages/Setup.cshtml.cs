using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Data.SqlServer;
using RoleStage.Server.Ai;
using RoleStage.Server.Auth;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Pages.Providers;

namespace RoleStage.Server.Pages;

/// <summary>初次設定：資料庫 → 管理員 → AI 來源（可跳過）。</summary>
public class SetupModel(DatabaseConfig dbConfig, SetupState state, IServiceProvider sp, TimeProvider time, Secrets secrets, AiService ai) : PageModel
{
    public string Step { get; set; } = "db";
    public string? Error { get; set; }
    public string? Message { get; set; }
    public bool LocalDb => SqlServerSetup.LocalDbAvailable;
    /// <summary>已經設定過資料庫，但連不上或無法建立資料表（啟動時還在連線的不算）。</summary>
    public bool StartupError => dbConfig.IsConfigured && !dbConfig.IsReady && dbConfig.LastError != null;
    public string? StartupErrorText => dbConfig.LastError;
    public bool CanEditDb => !dbConfig.IsConfigured || IsLocal();
    [BindProperty] public string? ConnectionString { get; set; }
    [BindProperty] public string? UserName { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public string? Confirm { get; set; }
    [BindProperty] public string? Action { get; set; }
    [BindProperty] public ProviderForm Form { get; set; } = new() { Name = "預設", IsDefault = true };

    private bool IsLocal()
    {
        var ip = HttpContext.Connection.RemoteIpAddress;
        return ip == null || IPAddress.IsLoopback(ip);
    }

    private async Task<string> CurrentStepAsync()
    {
        if (!dbConfig.IsReady) return "db";
        if (!await state.HasAdminAsync()) return "admin";
        return "ai";
    }

    public async Task<IActionResult> OnGetAsync()
    {
        // 剛啟動時資料庫可能還在連線、建立資料表：等它完成，不要誤報連不上
        await dbConfig.EnsureReadyAsync(sp, HttpContext.RequestAborted);
        Step = await CurrentStepAsync();
        // 設定完成後只有管理員能進來設定 AI 來源
        if (Step == "ai" && !User.IsAdmin()) return Redirect("/login");
        // 已經有 AI 來源就是設定完成了，之後到「AI 來源」頁管理
        if (Step == "ai")
        {
            using var scope = sp.CreateScope();
            if (await scope.ServiceProvider.GetRequiredService<RoleStageDb>().AiProviders.AnyAsync()) return Redirect("/");
        }
        return Page();
    }

    public async Task<IActionResult> OnPostDbAsync()
    {
        Step = "db";
        if (dbConfig.IsReady && await state.HasAdminAsync()) return Redirect("/");
        if (!CanEditDb) { Error = "只能在伺服器本機修改連線字串"; return Page(); }
        var cs = ConnectionString?.Trim();
        if (string.IsNullOrEmpty(cs))
        {
            if (!LocalDb) { Error = "這台電腦沒有 LocalDB，請填連線字串"; return Page(); }
            cs = SqlServerSetup.LocalDbConnectionString;
        }
        var err = await DatabaseConfig.TestAsync(cs, HttpContext.RequestAborted);
        if (err != null) { Error = err; return Page(); }
        if (Action == "test") { Message = "連線成功。"; return Page(); }
        await dbConfig.SaveAsync(cs, HttpContext.RequestAborted);
        try
        {
            await dbConfig.MigrateAsync(sp, HttpContext.RequestAborted);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Error = "連線字串已儲存，但無法建立資料表：" + e.Message;
            return Page();
        }
        return Redirect("/setup");
    }

    public async Task<IActionResult> OnPostRetryAsync()
    {
        try
        {
            await dbConfig.MigrateAsync(sp, HttpContext.RequestAborted);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Step = "db";
            Error = "還是連不上：" + e.Message;
            return Page();
        }
        return Redirect("/setup");
    }

    public async Task<IActionResult> OnPostAdminAsync()
    {
        Step = await CurrentStepAsync();
        if (Step != "admin") return Redirect("/setup");
        var name = (UserName ?? "").Trim();
        if (name.Length is < 2 or > 64) { Error = "帳號需為 2 到 64 個字元"; return Page(); }
        if ((Password ?? "").Length < 8) { Error = "密碼至少 8 個字元"; return Page(); }
        if (Password != Confirm) { Error = "兩次輸入的密碼不一樣"; return Page(); }
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        if (await db.AdminUsers.AnyAsync()) return Redirect("/setup");
        var u = new AdminUser { UserName = name, NormalizedUserName = name.ToUpperInvariant(), CreatedAt = time.GetUtcNow().UtcDateTime };
        u.PasswordHash = new PasswordHasher<AdminUser>().HashPassword(u, Password!);
        db.AdminUsers.Add(u);
        await db.SaveChangesAsync();
        state.AdminCreated();
        await LoginModel.SignInAdminAsync(HttpContext, u);
        return Redirect("/setup");
    }

    public async Task<IActionResult> OnPostAiAsync()
    {
        Step = "ai";
        if (!User.IsAdmin()) return Redirect("/login");
        Form.Name ??= "預設";
        if (Form.Validate() is { } bad) { Error = bad; return Page(); }
        var p = new AiProvider { CreatedAt = time.GetUtcNow().UtcDateTime };
        Form.ApplyTo(p, secrets);
        if (Action == "test")
        {
            var (ok, msg) = await ai.TestAsync(p, HttpContext.RequestAborted);
            if (ok) Message = msg; else Error = msg;
            Form.KeepTestedKey(secrets);
            return Page();
        }
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        if (p.IsDefault) await db.AiProviders.ExecuteUpdateAsync(x => x.SetProperty(y => y.IsDefault, false));
        db.AiProviders.Add(p);
        await db.SaveChangesAsync();
        TempData["Flash"] = "設定完成。接下來可以到「角色庫」匯入角色，再到「場次」建一場試聊。";
        return Redirect("/");
    }
}
