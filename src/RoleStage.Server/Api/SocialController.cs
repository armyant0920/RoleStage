using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoleStage.Server.Auth;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Social;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Api;

public sealed record SocialAckRequest(bool Ok, string? Error);
public sealed record SocialApproveRequest(string? Text);

/// <summary>
/// 社群平台（瀏覽器擴充功能用，以用戶端金鑰呼叫）：擴充功能把使用者瀏覽時畫面上的貼文、個人頁、動態送來；
/// 面板上可以設定追蹤這個帳號、這是我。趨勢、預演與學習在 RoleStage 的平台管理頁。
/// </summary>
[ApiController]
[Route("api/social")]
[Authorize(Policy = AuthNames.ClientPolicy)]
public sealed class SocialController(SocialService social, RoleStage.Data.RoleStageDb db, SecurityLog log) : ControllerBase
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

    private async Task<IActionResult> Do(Func<int, Task> f)
    {
        if (User.ClientId() is not int cid) return ApiProblem.Create(403, "client_required", "需要用戶端金鑰");
        try { await f(cid); return NoContent(); }
        catch (StageException e) { return ApiProblem.Create(e.Status, e.Code, e.Message); }
    }

    /// <summary>一張圖片或一支影片（封面與網址）。ingest 回應的 mediaWanted 列出要送的貼文。</summary>
    [HttpPost("media")]
    [RequestSizeLimit(5_000_000)]
    public Task<IActionResult> Media(SocialMediaRequest req, CancellationToken ct) => Do(cid => social.SaveMediaAsync(cid, req, ct));

    /// <summary>帳號的大頭貼。ingest 回應的 avatarWanted 列出要送的帳號。</summary>
    [HttpPost("avatar")]
    public Task<IActionResult> Avatar(SocialAvatarRequest req, CancellationToken ct) => Do(cid => social.SaveAvatarAsync(cid, req, ct));

    /// <summary>要送出的貼文（SendAfter 之後送）與等你決定的草稿。</summary>
    [HttpGet("outbox")]
    public Task<ActionResult<SocialOutbox>> Outbox([FromQuery] string? platform, CancellationToken ct)
        => Run(async cid => (await social.OutboxAsync(cid, platform, ct)) with { CanApprove = await ApprovePolicy.CanApproveAsync(db, cid, ct) });

    /// <summary>開始送這篇（只有一個分頁拿得到；拿不到回 409）。送完一定要回報結果。</summary>
    [HttpPost("outbox/{id:long}/claim")]
    public Task<IActionResult> Claim(long id, CancellationToken ct) => Do(cid => social.ClaimAsync(cid, id, ct));

    /// <summary>送出的結果。</summary>
    [HttpPost("outbox/{id:long}/ack")]
    public Task<IActionResult> Ack(long id, SocialAckRequest req, CancellationToken ct) => Do(cid => social.AckAsync(cid, id, req.Ok, req.Error, ct));

    /// <summary>倒數中取消（改回草稿）。</summary>
    [HttpPost("outbox/{id:long}/hold")]
    public Task<IActionResult> Hold(long id, CancellationToken ct) => Do(cid => social.HoldAsync(cid, id, ct));

    /// <summary>核准草稿（可以帶改過的內容），馬上可以送。</summary>
    [HttpPost("drafts/{id:long}/approve")]
    public Task<IActionResult> Approve(long id, SocialApproveRequest req, CancellationToken ct)
        => Do(async cid => { await ApprovePolicy.RequireAsync(db, log, HttpContext, cid, ct); await social.ApproveAsync(cid, id, req.Text, ct); });

    /// <summary>不要這篇草稿。</summary>
    [HttpPost("drafts/{id:long}/reject")]
    public Task<IActionResult> Reject(long id, CancellationToken ct) => Do(cid => social.RejectAsync(cid, id, ct));

    /// <summary>一次把很多帳號（例如畫面上的追蹤中名單）設成在 RoleStage 追蹤或不追蹤。回應改變了幾個。</summary>
    [HttpPost("track-many")]
    public Task<ActionResult<int>> TrackMany(SocialTrackManyRequest req, CancellationToken ct) => Run(cid => social.TrackManyAsync(cid, req, ct));

    /// <summary>追蹤或取消追蹤一個帳號、標成自己的帳號。</summary>
    [HttpPost("account")]
    public Task<ActionResult<SocialAccountState>> Account(SocialAccountRequest req, CancellationToken ct) => Run(cid => social.SetAccountAsync(cid, req, ct));
}
