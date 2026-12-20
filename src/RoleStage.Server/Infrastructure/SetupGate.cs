using Microsoft.EntityFrameworkCore;
using RoleStage.Data;

namespace RoleStage.Server.Infrastructure;

/// <summary>
/// 初次設定還沒完成時，只開放設定精靈：網頁導到 /setup，API 回應 503 setup_required。
/// </summary>
public sealed class SetupState(DatabaseConfig db, IServiceScopeFactory scopes)
{
    private volatile bool _hasAdmin;

    public async Task<bool> HasAdminAsync()
    {
        if (_hasAdmin) return true;
        if (!db.IsReady) return false;
        using var scope = scopes.CreateScope();
        _hasAdmin = await scope.ServiceProvider.GetRequiredService<RoleStageDb>().AdminUsers.AnyAsync();
        return _hasAdmin;
    }

    public void AdminCreated() => _hasAdmin = true;

    public async Task<bool> IsCompleteAsync() => db.IsReady && await HasAdminAsync();
}

public sealed class SetupGateMiddleware(RequestDelegate next)
{
    private static readonly string[] Open = ["/setup", "/health", "/css", "/js", "/favicon"];

    public async Task InvokeAsync(HttpContext ctx, SetupState state)
    {
        var path = ctx.Request.Path.Value ?? "/";
        if (Open.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || await state.IsCompleteAsync())
        {
            await next(ctx);
            return;
        }
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            await ApiProblem.WriteAsync(ctx, 503, "setup_required", "RoleStage 還沒完成初次設定");
            return;
        }
        ctx.Response.Redirect("/setup");
    }
}
