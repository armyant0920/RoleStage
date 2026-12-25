using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Relay;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Api;

public sealed record RelayAckRequest(bool Ok, string? Error);

public sealed record RelayApproveRequest(string? Text);

/// <summary>
/// 代答（瀏覽器擴充功能用）。以用戶端金鑰呼叫：擴充功能定期送來對話列表與打開的對話裡的訊息，
/// 取回要送出的回覆，送完回報結果。代答的規則與分身在 RoleStage 的「代答」頁設定。
/// </summary>
[ApiController]
[Route("api/relay")]
[Authorize(Policy = AuthNames.ClientPolicy)]
public sealed class RelayController(RelayService relay, RoleStage.Data.RoleStageDb db, SecurityLog log) : ControllerBase
{
    private async Task<ActionResult<T>> Run<T>(Func<int, Task<T>> f)
    {
        if (User.ClientId() is not int cid) return ApiProblem.Create(403, "client_required", "需要用戶端金鑰");
        try { return await f(cid); }
        catch (StageException e) { return ApiProblem.Create(e.Status, e.Code, e.Message); }
    }

    private async Task<IActionResult> Do(Func<int, Task> f)
    {
        if (User.ClientId() is not int cid) return ApiProblem.Create(403, "client_required", "需要用戶端金鑰");
        try { await f(cid); return NoContent(); }
        catch (StageException e) { return ApiProblem.Create(e.Status, e.Code, e.Message); }
    }

    /// <summary>對話列表（每隔幾秒）。回應要打開讀完整訊息的對話（規則不是「只記錄」、而且列表上有變動的）。</summary>
    [HttpPost("snapshot")]
    public Task<ActionResult<RelaySnapshotResult>> Snapshot(RelaySnapshotRequest req, CancellationToken ct) => Run(cid => relay.SnapshotAsync(cid, req, ct));

    /// <summary>設定一個對話的處理方式（擴充功能的面板用）。回應設定後的值。</summary>
    [HttpPost("mode")]
    public Task<ActionResult<RelayMode>> Mode(RelayModeRequest req, CancellationToken ct) => Run(cid => relay.SetModeAsync(cid, req, ct));

    /// <summary>打開的對話裡看得到的訊息（由舊到新）。重複送沒關係，以日期、時間、傳送者與內容辨認。第一次讀到的只當背景、不回覆。</summary>
    [HttpPost("messages")]
    public Task<ActionResult<RelayMessagesResult>> Messages(RelayMessagesRequest req, CancellationToken ct) => Run(cid => relay.IngestAsync(cid, req, ct));

    /// <summary>要送出的回覆（SendAfter 之後送）與等待決定的草稿。</summary>
    [HttpGet("outbox")]
    public Task<ActionResult<RelayOutbox>> Outbox(CancellationToken ct)
        => Run(async cid => (await relay.OutboxAsync(cid, ct)) with { CanApprove = await ApprovePolicy.CanApproveAsync(db, cid, ct) });

    /// <summary>送出的結果。</summary>
    [HttpPost("outbox/{id:long}/ack")]
    public Task<IActionResult> Ack(long id, RelayAckRequest req, CancellationToken ct) => Do(cid => relay.AckAsync(cid, id, req.Ok, req.Error, ct));

    /// <summary>倒數中取消自動送出（改成草稿）。</summary>
    [HttpPost("outbox/{id:long}/hold")]
    public Task<IActionResult> Hold(long id, CancellationToken ct) => Do(cid => relay.HoldAsync(cid, id, ct));

    /// <summary>核准草稿（可以帶修改後的內容）。</summary>
    [HttpPost("drafts/{id:long}/approve")]
    public Task<IActionResult> Approve(long id, RelayApproveRequest req, CancellationToken ct)
        => Do(async cid => { await ApprovePolicy.RequireAsync(db, log, HttpContext, cid, ct); await relay.ApproveAsync(cid, id, req.Text, ct); });

    /// <summary>不要這則草稿。</summary>
    [HttpPost("drafts/{id:long}/reject")]
    public Task<IActionResult> Reject(long id, CancellationToken ct) => Do(cid => relay.RejectAsync(cid, id, ct));
}
