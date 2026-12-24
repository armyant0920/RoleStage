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
public sealed class AdminController(ConversationImport conv, StageService stages, StageExport export, PendingImports pending,
    Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataDictionaryFactory tempData, RoleStage.Data.RoleStageDb db, TimeProvider time) : ControllerBase, IActionFilter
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

    /// <summary>
    /// 寫入角色，需要時開一場。匯入場景檔或完整備份時（帶 Scene 權杖），角色照使用者的選擇處理完，接著匯入場次，
    /// 場次裡引用這些角色的地方指向使用者選的角色；結果放在下一頁的提示。
    /// </summary>
    [HttpPost("conversation/commit")]
    public async Task<ConvCommitResult> Commit(ConvCommitRequest req, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(req.Scene))
        {
            var r = await conv.CommitAsync(req, ct);
            if (req.Suggestion is int sid && await db.RelaySuggestions.FindAsync([sid], ct) is { } s)
            {
                s.Status = RoleStage.Data.Entities.RelaySuggestionStatus.Done;
                s.DoneAt = time.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(ct);
            }
            return r;
        }
        var json = pending.Get(req.Scene) ?? throw new StageException(410, "import_expired", "匯入的內容已經過期（超過一小時或伺服器重新啟動過），請重新匯入");
        StageExport.ParseBackup(json);
        req.Pk = true;
        req.MakeRoom = false;
        var res = await conv.CommitAsync(req, ct);
        var map = new Dictionary<string, int>();
        foreach (var (i, role) in res.Targets)
        {
            var r = req.Roles[i];
            foreach (var k in new[] { r.SrcName, r.SrcId, r.Name })
                if (!string.IsNullOrWhiteSpace(k)) map.TryAdd(k.Trim().ToLowerInvariant(), role.Id);
        }
        var x = await export.ImportBackupAsync(json, ct, map);
        pending.Remove(req.Scene);
        var parts = new List<string>();
        if (res.Created > 0) parts.Add("新建 " + res.Created + " 個");
        if (res.Updated > 0) parts.Add("整合或覆蓋 " + res.Updated + " 個（更新前已存一版）");
        if (res.Reused > 0) parts.Add("沿用角色庫的 " + res.Reused + " 個");
        var temp = tempData.GetTempData(HttpContext);
        temp["Flash"] = (parts.Count > 0 ? "角色：" + string.Join("、", parts) + "。" : "") + x.Summary();
        temp.Save();
        return new ConvCommitResult(res.Created, res.Updated, x.StageIds.Count == 1 ? x.StageIds[0] : null) { Reused = res.Reused };
    }
}
