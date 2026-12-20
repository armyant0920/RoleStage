using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using RoleStage.Server.Auth;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Api;

/// <summary>
/// 管理頁用的 API（管理員登入，POST 要帶 X-RoleStage 標頭擋跨站）：從對話紀錄建立角色、逐一選擇處理方式的角色包匯入。
/// 不給用戶端金鑰使用。
/// </summary>
[ApiController]
[Route("api/admin")]
[Authorize(Policy = AuthNames.AdminPolicy)]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class AdminController(ConversationImport conv, StageService stages, RoleStage.Data.RoleStageDb db) : ControllerBase, IActionFilter
{
    [NonAction]
    public void OnActionExecuting(ActionExecutingContext ctx)
    {
        if (!HttpMethods.IsGet(Request.Method) && Request.Headers["X-RoleStage"] != "1")
            ctx.Result = ApiProblem.Forbidden("csrf", "缺少 X-RoleStage 標頭");
    }

    [NonAction]
    public void OnActionExecuted(ActionExecutedContext ctx)
    {
        if (ctx.Exception is StageException e && !ctx.ExceptionHandled)
        {
            ctx.Result = ApiProblem.Create(e.Status, e.Code, e.Message);
            ctx.ExceptionHandled = true;
        }
    }

    public sealed record AnalyzeRequest(string Text);
    public sealed record AnalyzeResult(string? Raw, string? Error, long LogId);

    /// <summary>分析對話紀錄，辨識發言者與各自的設定。</summary>
    [HttpPost("conversation/analyze")]
    public async Task<AnalyzeResult> Analyze(AnalyzeRequest req, CancellationToken ct)
    {
        var (raw, err, id) = await conv.AnalyzeAsync(req.Text, ct);
        return new AnalyzeResult(raw, err, id);
    }

    public sealed record MergeRequest(int RoleId, List<PromptBuilder.RoleFields> Srcs, List<string>? Lines, string? RoomName, bool Pk);

    /// <summary>把新的設定整合進既有角色（還沒寫入）。</summary>
    [HttpPost("conversation/merge")]
    public Task<MergeResult> Merge(MergeRequest req, CancellationToken ct)
        => conv.MergeAsync(req.RoleId, req.Srcs, req.Lines ?? [], req.RoomName ?? "", req.Pk, ct);

    /// <summary>上傳一張圖（還沒有場次時，例如開新場次的資料附圖）。</summary>
    [HttpPost("images")]
    public async Task<ImageDto> UploadImage(ImageUploadRequest req, CancellationToken ct) => new((await stages.UploadImageAsync(null, req.Data, ct)).Id);

    [HttpGet("images/{imageId:long}")]
    public async Task<IActionResult> Image(long imageId, CancellationToken ct)
    {
        var img = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(db.StageImages, i => i.Id == imageId, ct);
        return img == null ? ApiProblem.NotFound("image_not_found", "找不到這張圖") : File(img.Data, img.MediaType);
    }

    /// <summary>寫入角色，需要時開一場。</summary>
    [HttpPost("conversation/commit")]
    public Task<ConvCommitResult> Commit(ConvCommitRequest req, CancellationToken ct) => conv.CommitAsync(req, ct);
}
