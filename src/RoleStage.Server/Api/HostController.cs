using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Api;

/// <summary>
/// 主持人專用：私下交代、資料、目標、內心獨白、自評、控制。
/// 可以用主持頁的登入（Cookie，需帶 X-RoleStage 標頭）或有主持權限的用戶端金鑰呼叫。
/// </summary>
[ApiController]
[Route("api/stages/{id:int}/host")]
[Authorize(AuthenticationSchemes = AuthNames.Cookie + "," + AuthNames.ApiKey)]
public sealed class HostController(RoleStageDb db, StageService stages, StageEngine engine, MeetingService meeting, StageExport export, InviteService invites) : ControllerBase, IAsyncActionFilter
{
    private Stage _s = null!;

    [NonAction]
    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        var id = int.Parse((string)ctx.RouteData.Values["id"]!, System.Globalization.CultureInfo.InvariantCulture);
        var u = User;
        int? clientId = null;
        if (u.Identity?.AuthenticationType == AuthNames.ApiKey)
        {
            if (!u.HasHostAccess()) { ctx.Result = ApiProblem.Forbidden("host_access_required", "這把金鑰沒有主持權限"); return; }
            clientId = u.ClientId();
        }
        else
        {
            // Cookie：擋跨站請求（自訂標頭無法由別的網站送出）
            if (!HttpMethods.IsGet(Request.Method) && Request.Headers["X-RoleStage"] != "1")
            {
                ctx.Result = ApiProblem.Forbidden("csrf", "缺少 X-RoleStage 標頭");
                return;
            }
            if (!u.CanHost(id)) { ctx.Result = ApiProblem.NotFound("stage_not_found", "找不到這場對話"); return; }
        }
        try
        {
            _s = await stages.GetAsync(id, clientId, ctx.HttpContext.RequestAborted);
        }
        catch (StageException e)
        {
            ctx.Result = ApiProblem.Create(e.Status, e.Code, e.Message);
            return;
        }
        var done = await next();
        if (done.Exception is StageException se && !done.ExceptionHandled)
        {
            done.Result = ApiProblem.Create(se.Status, se.Code, se.Message);
            done.ExceptionHandled = true;
        }
    }

    /// <summary>主持人看到的全部內容。</summary>
    [HttpGet]
    public async Task<HostViewDto> Get([FromQuery] int afterSeq = 0, CancellationToken ct = default)
    {
        var s = _s;
        var humans = s.Humans.ToDictionary(h => h.Id);
        var msgs = await db.StageMessages.AsNoTracking().Where(m => m.StageId == s.Id && m.Seq > afterSeq).OrderBy(m => m.Seq).ToListAsync(ct);
        var thoughts = await db.Thoughts.AsNoTracking().Where(t => t.StageId == s.Id).OrderBy(t => t.Id).ToListAsync(ct);
        var selfs = await db.SelfChecks.AsNoTracking().Where(t => t.StageId == s.Id).OrderBy(t => t.Id).ToListAsync(ct);
        return new HostViewDto(
            StageMapper.ToDto(s, engine), s.Goal, s.GoalAuto, s.ThoughtsOn, s.LimitMinutes, s.StartedAt, s.AiProviderId,
            StageEngine.ReadGoal(s.GoalState), s.RecapText,
            s.Roles.OrderBy(r => r.Position).Select(r => new HostStageRoleDto(r.RoleId, r.Role.Name, r.Role.Color, r.Muted, r.Brief)).ToList(),
            s.Documents.OrderBy(d => d.Position).Select(d => new HostDocDto { Title = d.Title, Text = d.Text, VisibleToAll = d.VisibleToAll, VisibleRoleIds = d.VisibleRoleIdList().ToList(), ImageIds = ImageIdList.Parse(d.ImageIds).ToList() }).ToList(),
            msgs.Select(m => new HostMessageDto(m.Seq, m.Id, m.Kind, StageMapper.Speaker(m, humans), m.Text, m.HostOnly, m.Puppet, m.RetractedAt != null, m.CreatedAt, m.RoundId, ImageIdList.Parse(m.ImageIds))).ToList(),
            thoughts.Select(t => new ThoughtDto(t.Id, t.RoleId, t.Text, t.AfterMessageId, t.CreatedAt)).ToList(),
            selfs.Select(x => new SelfCheckDto(x.RoleId, x.Progress, x.View, x.Need, x.CreatedAt)).ToList(),
            engine.State(s.Id).LastError, s.Spectate, s.ThinkLite, s.Channel.ToString());
    }

    /// <summary>某一輪每個角色的送出紀錄（編號、結果、洩漏檢查）。</summary>
    [HttpGet("rounds/{roundId:guid}")]
    public async Task<List<RoundLogDto>> Round(int id, Guid roundId, CancellationToken ct)
        => await db.PromptLogs.AsNoTracking().Where(p => p.StageId == _s.Id && p.RoundId == roundId).OrderBy(p => p.Id)
            .Select(p => new RoundLogDto(p.Id, p.RoleId, p.Summary, p.Leaks, p.Error)).ToListAsync(ct);

    /// <summary>設定角色的私下交代或靜音。</summary>
    [HttpPut("roles/{roleId:int}")]
    public async Task<IActionResult> PutRole(int id, int roleId, HostRoleRequest req, CancellationToken ct)
    {
        var sr = _s.Roles.FirstOrDefault(r => r.RoleId == roleId) ?? throw new StageException(404, "role_not_in_stage", "這個角色不在這場對話中");
        if (req.Brief != null) sr.Brief = req.Brief.Trim();
        if (req.Muted != null) sr.Muted = req.Muted.Value;
        await stages.SaveAsync(_s, ct);
        return NoContent();
    }

    /// <summary>目標、內心獨白、限時、AI 來源。</summary>
    [HttpPut("settings")]
    public async Task<IActionResult> PutSettings(int id, HostSettingsRequest req, CancellationToken ct)
    {
        var s = _s;
        if (req.Name != null && req.Name.Trim().Length > 0) s.Name = TextUtil.Clip(req.Name.Trim(), 100);
        if (req.Topic != null) s.Topic = req.Topic.Trim();
        if (req.MaxTurns != null) s.MaxTurns = req.MaxTurns.Value;
        if (req.QuietSeconds != null) s.QuietSeconds = req.QuietSeconds.Value;
        if (req.Goal != null)
        {
            if (req.Goal.Trim() != s.Goal) s.GoalState = null;
            s.Goal = req.Goal.Trim();
        }
        if (req.GoalAuto != null) s.GoalAuto = req.GoalAuto.Value;
        if (req.ThoughtsOn != null) s.ThoughtsOn = req.ThoughtsOn.Value;
        if (req.LimitMinutes != null) s.LimitMinutes = req.LimitMinutes.Value;
        if (req.UseDefaultProvider == true) s.AiProviderId = null;
        else if (req.AiProviderId != null)
        {
            if (!await db.AiProviders.AnyAsync(p => p.Id == req.AiProviderId, ct)) throw new StageException(404, "provider_not_found", "找不到這個 AI 來源");
            s.AiProviderId = req.AiProviderId;
        }
        await stages.SaveAsync(s, ct);
        return NoContent();
    }

    /// <summary>加入角色。</summary>
    /// <summary>接在外部平台（ChatNow）的場次：角色的加入與移出在平台上做，主持頁不能直接改，以免機器人和角色對不起來。</summary>
    private void RequireNoChannel(string what)
    {
        if (_s.Channel != StageChannel.None)
            throw new StageException(409, "channel_managed", "這一場接在 ChatNow 群組：" + what);
    }

    [HttpPost("roles")]
    public async Task<IActionResult> AddRole(int id, AddRoleRequest req, CancellationToken ct)
    {
        RequireNoChannel("請在群組的「AI 角色」加入角色");
        await stages.AddRoleAsync(_s, req.RoleId, announce: true, ct);
        return NoContent();
    }

    /// <summary>移出角色。</summary>
    [HttpDelete("roles/{roleId:int}")]
    public async Task<IActionResult> RemoveRole(int id, int roleId, CancellationToken ct)
    {
        RequireNoChannel("請在群組的「AI 角色」移出角色");
        await stages.RemoveRoleAsync(_s, roleId, ct);
        return NoContent();
    }

    /// <summary>修改真人的名稱、身分或是否在場。</summary>
    [HttpPut("humans/{externalId}")]
    public async Task<IActionResult> PutHuman(int id, string externalId, HumanDto req, CancellationToken ct)
    {
        var h = _s.Humans.FirstOrDefault(x => x.ExternalId == externalId) ?? throw new StageException(404, "human_not_found", "找不到這位真人");
        if (req.Name != null && req.Name.Trim().Length > 0) h.Name = TextUtil.Clip(req.Name.Trim(), 64);
        if (req.Identity != null) h.Identity = TextUtil.Clip(req.Identity.Trim(), 300);
        if (req.Present != null) h.Present = req.Present.Value;
        await stages.SaveAsync(_s, ct);
        return NoContent();
    }

    /// <summary>整批取代資料（最多 12 份）。</summary>
    [HttpPut("documents")]
    public async Task<IActionResult> PutDocs(int id, List<HostDocDto> docs, CancellationToken ct)
    {
        if (docs.Count > 12) throw new StageException(400, "too_many_documents", "資料最多 12 份");
        var roleIds = _s.Roles.Select(r => r.RoleId).ToHashSet();
        var imgs = new List<string>();
        foreach (var d in docs) imgs.Add(ImageIdList.Join(await stages.ClaimImagesAsync(_s.Id, d.ImageIds, 4, ct)));
        db.StageDocuments.RemoveRange(_s.Documents);
        _s.Documents.Clear();
        var i = 0;
        foreach (var d in docs)
        {
            _s.Documents.Add(new StageDocument
            {
                StageId = _s.Id, Title = d.Title.Trim(), Text = d.Text, VisibleToAll = d.VisibleToAll, Position = i, ImageIds = imgs[i++],
                VisibleRoleIds = string.Join(",", d.VisibleRoleIds.Where(roleIds.Contains).Distinct()),
            });
        }
        await stages.SaveAsync(_s, ct);
        return NoContent();
    }

    /// <summary>旁白（公開，不屬於任何人）。</summary>
    [HttpPost("narrate")]
    public async Task<IActionResult> Narrate(int id, HostTextRequest req, CancellationToken ct)
    {
        await stages.NarrateAsync(_s, req.Text, ct);
        return NoContent();
    }

    /// <summary>代替角色發言。</summary>
    [HttpPost("puppet")]
    public async Task<IActionResult> Puppet(int id, HostTextRequest req, CancellationToken ct)
    {
        if (req.RoleId == null) throw new StageException(400, "role_required", "需要 roleId");
        await stages.PuppetAsync(_s, req.RoleId.Value, req.Text, ct);
        return NoContent();
    }

    /// <summary>以一位測試用的真人發言（在主持頁試聊用）。</summary>
    [HttpPost("as-human")]
    public async Task<IActionResult> AsHuman(int id, PostMessageRequest req, CancellationToken ct)
    {
        RequireNoChannel("真人請直接在群組裡發言（這裡只能下旁白或代替角色發言，會送到群組）");
        await stages.PostHumanAsync(_s, new HumanInput(req.Human.ExternalId, req.Human.Name ?? "", req.Human.Identity), req.Text, req.ExternalId, ct, req.ImageIds);
        return NoContent();
    }

    /// <summary>收回一則訊息（以 seq 指定）。</summary>
    [HttpPost("messages/{seq:int}/retract")]
    public async Task<IActionResult> Retract(int id, int seq, CancellationToken ct)
    {
        var m = await db.StageMessages.FirstOrDefaultAsync(x => x.StageId == _s.Id && x.Seq == seq, ct) ?? throw new StageException(404, "message_not_found", "找不到這則訊息");
        await stages.RetractAsync(_s.Id, m, ct);
        return NoContent();
    }

    /// <summary>pause（暫停自動續聊）、resume（繼續）、nudge（點名，需 roleId）、checkGoal（立即檢查目標）、end、reopen。</summary>
    [HttpPost("control")]
    public async Task<IActionResult> Control(int id, HostControlRequest req, CancellationToken ct)
    {
        switch (req.Action)
        {
            case "pause": engine.Pause(_s.Id); break;
            case "resume":
                if (_s.Status != StageStatus.Open) throw new StageException(409, "stage_ended", "對話已結束，先重新開始");
                engine.Resume(_s.Id);
                break;
            case "nudge":
                if (req.RoleId == null || _s.Roles.All(r => r.RoleId != req.RoleId)) throw new StageException(404, "role_not_in_stage", "這個角色不在這場對話中");
                if (_s.Status != StageStatus.Open) throw new StageException(409, "stage_ended", "對話已結束，先重新開始");
                if (engine.Nudge(_s.Id, req.RoleId.Value) is { } why) throw new StageException(409, "busy", why);
                break;
            case "checkGoal":
                if (_s.Goal.Trim().Length == 0) throw new StageException(400, "no_goal", "這場沒有設定目標");
                engine.CheckGoalLater(_s.Id, manual: true);
                break;
            case "end": await stages.SetStatusAsync(_s, StageStatus.Ended, ct); break;
            case "reopen": await stages.SetStatusAsync(_s, StageStatus.Open, ct); break;
            default: throw new StageException(400, "unknown_action", "不認得的動作：" + req.Action);
        }
        return NoContent();
    }

    /// <summary>主持人正在輸入（主持頁每兩秒送一次）：角色先等一下再開口。</summary>
    [HttpPost("typing")]
    public IActionResult Typing(int id)
    {
        engine.Typing(_s.Id);
        return NoContent();
    }

    // ---------------- 附圖 ----------------

    /// <summary>上傳一張附圖（訊息或資料用）。</summary>
    [HttpPost("images")]
    public async Task<ImageDto> UploadImage(int id, ImageUploadRequest req, CancellationToken ct)
        => new((await stages.UploadImageAsync(_s.Id, req.Data, ct)).Id);

    /// <summary>這一場的附圖（含資料的附圖）。</summary>
    [HttpGet("images/{imageId:long}")]
    public async Task<IActionResult> Image(int id, long imageId, CancellationToken ct)
    {
        var img = await db.StageImages.AsNoTracking().FirstOrDefaultAsync(i => i.Id == imageId && i.StageId == _s.Id, ct);
        return img == null ? ApiProblem.NotFound("image_not_found", "找不到這張圖") : File(img.Data, img.MediaType);
    }

    // ---------------- 散會：記憶 ----------------

    /// <summary>請角色以第一人稱寫下這場的重點（草稿，還沒寫進角色）。每個角色一次 AI 呼叫（快速等級）。</summary>
    [HttpPost("memories/drafts")]
    public Task<List<MemoryDraft>> DraftMemories(int id, MemoryDraftRequest req, CancellationToken ct)
        => meeting.DraftMemoriesAsync(_s.Id, req.RoleIds ?? _s.Roles.OrderBy(r => r.Position).Select(r => r.RoleId).ToList(), ct);

    /// <summary>把記憶寫進角色（寫入前自動存一版；超過 700 字的會請 AI 整理）。</summary>
    [HttpPost("memories")]
    public Task<MemorySaveResult> SaveMemories(int id, MemorySaveRequest req, CancellationToken ct)
        => meeting.SaveMemoriesAsync(_s.Id, req.Items.Select(x => new MemoryItem(x.RoleId, x.Text)), ct);

    // ---------------- 觀察報告 ----------------

    /// <summary>這場已存的觀察報告（新的在前）。</summary>
    [HttpGet("reports")]
    public async Task<List<StageReportDto>> Reports(int id, CancellationToken ct)
        => await db.StageReports.AsNoTracking().Where(r => r.StageId == _s.Id).OrderByDescending(r => r.Id)
            .Select(r => new StageReportDto(r.Id, r.RoleId, r.RoleName, r.Subject, r.SubjectLabel, r.Focus, r.Text, r.CreatedAt)).ToListAsync(ct);

    /// <summary>請角色各寫一份觀察報告。每份都是獨立的呼叫，只帶那個角色看得到的內容。</summary>
    [HttpPost("reports")]
    public Task<List<ReportResult>> CreateReports(int id, ReportRequest req, CancellationToken ct)
        => meeting.GenerateReportsAsync(_s.Id, req.RoleIds ?? _s.Roles.OrderBy(r => r.Position).Select(r => r.RoleId).ToList(), req.Subject, req.Focus, ct);

    /// <summary>觀察報告的 Markdown（ids 不傳就是全部）。</summary>
    [HttpGet("reports/markdown")]
    public async Task<IActionResult> ReportsMarkdown(int id, [FromQuery] string? ids, CancellationToken ct)
    {
        var want = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => long.TryParse(x, out var v) ? v : 0).Where(x => x > 0).ToHashSet();
        var list = await db.StageReports.AsNoTracking().Where(r => r.StageId == _s.Id).OrderBy(r => r.Id).ToListAsync(ct);
        if (want.Count > 0) list = list.Where(r => want.Contains(r.Id)).ToList();
        return File(System.Text.Encoding.UTF8.GetBytes(MeetingService.ReportsMarkdown(_s.Name, list)), "text/markdown; charset=utf-8", "觀察報告-" + _s.Id + ".md");
    }

    [HttpDelete("reports/{reportId:long}")]
    public async Task<IActionResult> DeleteReport(int id, long reportId, CancellationToken ct)
    {
        await db.StageReports.Where(r => r.StageId == _s.Id && r.Id == reportId).ExecuteDeleteAsync(ct);
        return NoContent();
    }

    // ---------------- 匯出與另存 ----------------

    /// <summary>
    /// 匯出對話（Markdown）。預設只有公開內容與觀察報告；勾選的私密內容只有主持人看得到，匯出前想好檔案會給誰。
    /// </summary>
    [HttpGet("export/markdown")]
    public async Task<IActionResult> ExportMarkdown(int id, [FromQuery] bool sys = false, [FromQuery] bool thoughts = false, [FromQuery] bool briefs = false,
        [FromQuery] bool docs = false, [FromQuery] bool reports = true, [FromQuery] bool retracted = false, CancellationToken ct = default)
    {
        var (name, text) = await export.MarkdownAsync(_s.Id, new MarkdownOptions(sys, thoughts, briefs, docs, reports, retracted), ct);
        return File(System.Text.Encoding.UTF8.GetBytes(text), "text/markdown; charset=utf-8", name);
    }

    /// <summary>這一場的完整備份（multi-role-chat v1，和成品互通；含角色庫的所有角色）。</summary>
    [HttpGet("export/backup")]
    public async Task<IActionResult> ExportBackup(int id, CancellationToken ct)
        => File(System.Text.Encoding.UTF8.GetBytes(await export.BackupAsync([_s.Id], ct)), "application/json; charset=utf-8", StageExport.SafeName(_s.Name) + ".json");

    /// <summary>另存成新場次：用這一場的設定開一場新的（不帶對話），這一場不變。</summary>
    [HttpPost("clone")]
    public async Task<CloneResultDto> Clone(int id, CloneRequest req, CancellationToken ct)
    {
        var s = await export.CloneAsync(_s.Id, req.Name, ct);
        if (_s.ClientId != null) { s.ClientId = _s.ClientId; await db.SaveChangesAsync(ct); }
        return new CloneResultDto(s.Id, s.Name);
    }

    // ---------------- 邀請連結 ----------------

    private static InviteDto Map(StageInvite i) => new(i.Id, i.Kind, i.RoleId, i.Name, i.CreatedAt, i.JoinedAt, i.LastSeenAt, i.RevokedAt != null);

    /// <summary>這一場的邀請連結（連結本身只在建立時顯示）。</summary>
    [HttpGet("invites")]
    public async Task<List<InviteDto>> Invites(int id, CancellationToken ct)
        => (await db.StageInvites.AsNoTracking().Where(i => i.StageId == _s.Id).OrderBy(i => i.Id).ToListAsync(ct)).Select(Map).ToList();

    /// <summary>
    /// 產生邀請連結：參與者以真人身分加入、只看得到公開內容；觀察員代表一個角色，看得到他的私密內容並可以耳語。
    /// </summary>
    [HttpPost("invites")]
    public async Task<InviteCreatedDto> CreateInvite(int id, InviteRequest req, CancellationToken ct)
    {
        var (inv, token) = await invites.CreateAsync(_s, req.Kind, req.RoleId, req.Name, ct);
        return new InviteCreatedDto(Map(inv), $"{Request.Scheme}://{Request.Host}/join?t={Uri.EscapeDataString(token)}");
    }

    /// <summary>撤銷邀請：對方立刻無法再讀取或發言；參與者標成不在場。</summary>
    [HttpDelete("invites/{inviteId:long}")]
    public async Task<IActionResult> RevokeInvite(int id, long inviteId, CancellationToken ct)
    {
        await invites.RevokeAsync(_s, inviteId, ct);
        return NoContent();
    }
}
