using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoleStage.Server.Auth;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Social;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Api;

/// <summary>
/// 社群平台（瀏覽器擴充功能用，以用戶端金鑰呼叫）：擴充功能把使用者瀏覽時畫面上的貼文、個人頁、動態送來；
/// 面板上可以設定追蹤這個帳號、這是我。趨勢、預演與學習在 RoleStage 的平台管理頁。
/// </summary>
[ApiController]
[Route("api/social")]
[Authorize(Policy = AuthNames.ClientPolicy)]
public sealed class SocialController(SocialService social) : ControllerBase
{
    private async Task<ActionResult<T>> Run<T>(Func<int, Task<T>> f)
    {
        if (User.ClientId() is not int cid) return ApiProblem.Create(403, "client_required", "需要用戶端金鑰");
        try { return await f(cid); }
        catch (StageException e) { return ApiProblem.Create(e.Status, e.Code, e.Message); }
    }

    /// <summary>畫面上看到的貼文、個人頁與動態。重複送沒關係，以貼文代號辨認同一篇。回應追蹤中的帳號。</summary>
    [HttpPost("ingest")]
    public Task<ActionResult<SocialIngestResult>> Ingest(SocialIngestRequest req, CancellationToken ct) => Run(cid => social.IngestAsync(cid, req, ct));

    /// <summary>追蹤或取消追蹤一個帳號、標成自己的帳號。</summary>
    [HttpPost("account")]
    public Task<ActionResult<SocialAccountState>> Account(SocialAccountRequest req, CancellationToken ct) => Run(cid => social.SetAccountAsync(cid, req, ct));
}
