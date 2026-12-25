using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Auth;

/// <summary>金鑰能不能核准送出（用戶端頁可以關掉：關掉時草稿只能在 RoleStage 登入後核准）。</summary>
public static class ApprovePolicy
{
    public static async Task<bool> CanApproveAsync(RoleStageDb db, int clientId, CancellationToken ct)
        => !await db.ApiClients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.NoApprove).FirstOrDefaultAsync(ct);

    /// <summary>不能核准時記在安全紀錄並丟出 403。</summary>
    public static async Task RequireAsync(RoleStageDb db, SecurityLog log, HttpContext ctx, int clientId, CancellationToken ct)
    {
        if (await CanApproveAsync(db, clientId, ct)) return;
        var name = await db.ApiClients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.Name).FirstOrDefaultAsync(ct) ?? "";
        await log.AddAsync("approve-denied", "金鑰：" + name, ctx, ctx.Request.Path, ct);
        throw new StageException(403, "approve_denied", "這把金鑰不能核准送出：請到 RoleStage 的管理頁登入後核准（用戶端頁可以設定）");
    }
}
