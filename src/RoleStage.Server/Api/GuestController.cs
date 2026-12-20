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

public sealed record GuestMeDto(string Kind, string Name, int? RoleId, string? RoleName, string? RoleColor, string? HumanExternalId);

public sealed record GuestMessageDto(int Seq, MessageKind Kind, string Name, int? RoleId, string? Color, bool Mine, string Text, bool Retracted, DateTime CreatedAt, long[] ImageIds);

public sealed record GuestDocDto(string Title, string Text, long[] ImageIds);

public sealed record GuestTextDto(string Text, bool Once, DateTime CreatedAt);

/// <summary>觀察員看得到的：他代表的角色的設定、私下交代、資料、內心獨白與自己的耳語。</summary>
public sealed record GuestPrivateDto(string Persona, string Skills, string Style, string Memory, string Brief, List<GuestDocDto> Docs,
    List<GuestTextDto> Thoughts, List<GuestTextDto> Whispers);

public sealed record GuestViewDto(int Id, string Name, string Topic, StageStatus Status, bool Spectate, GuestMeDto Me, List<StageRoleDto> Roles,
    List<GuestMessageDto> Items, int Last, StageActivityDto Activity, GuestPrivateDto? Private, int LimitMinutes, DateTime? StartedAt);

public sealed class WhisperRequest
{
    [System.ComponentModel.DataAnnotations.StringLength(500)]
    public string Text { get; set; } = "";
    /// <summary>true：只影響下一次發言；false：寫進私下交代，之後都記得。</summary>
    public bool Once { get; set; } = true;
}

/// <summary>
/// 邀請連結進來的人（參與者、觀察員）用的 API。只回傳這個人可以看到的內容：
/// 參與者只有公開內容；觀察員另外看得到他代表的角色的私密內容。
/// </summary>
[ApiController]
[Route("api/stages/{id:int}/guest")]
[Authorize(AuthenticationSchemes = AuthNames.Cookie)]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class GuestController(RoleStageDb db, StageService stages, InviteService invites, StageEngine engine, StageStore store, TimeProvider time) : ControllerBase, IAsyncActionFilter
{
    private Stage _s = null!;
    private StageInvite _inv = null!;

    [NonAction]
    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        var id = int.Parse((string)ctx.RouteData.Values["id"]!, System.Globalization.CultureInfo.InvariantCulture);
        if (!HttpMethods.IsGet(Request.Method) && Request.Headers["X-RoleStage"] != "1") { ctx.Result = ApiProblem.Forbidden("csrf", "缺少 X-RoleStage 標頭"); return; }
        var inv = await invites.ForUserAsync(User, id, ctx.HttpContext.RequestAborted);
        if (inv == null) { ctx.Result = ApiProblem.NotFound("stage_not_found", "找不到這場對話，或邀請已經撤銷"); return; }
        _inv = inv;
        _s = await stages.GetAsync(id, null, ctx.HttpContext.RequestAborted);
        var done = await next();
        if (done.Exception is StageException se && !done.ExceptionHandled)
        {
            done.Result = ApiProblem.Create(se.Status, se.Code, se.Message);
            done.ExceptionHandled = true;
        }
    }

    private bool Observer => _inv.Kind == InviteKind.Observer;
    private StageRole? MyRole => Observer ? _s.Roles.FirstOrDefault(r => r.RoleId == _inv.RoleId) : null;

    /// <summary>公開訊息（after 之後；wait 秒內有新訊息才回）。觀察員另外拿到角色的私密內容。</summary>
    [HttpGet]
    public async Task<GuestViewDto> Get([FromQuery] int after = 0, [FromQuery] int wait = 0, CancellationToken ct = default)
    {
        var id = _s.Id;
        async Task<List<StageMessage>> Load() => await db.StageMessages.AsNoTracking().Where(m => m.StageId == id && m.Seq > after && !m.HostOnly).OrderBy(m => m.Seq).Take(500).ToListAsync(ct);
        var deadline = time.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(wait, 0, 30));
        var changed = store.Changed(id);
        var items = await Load();
        while (items.Count == 0 && !ct.IsCancellationRequested && time.GetUtcNow() < deadline)
        {
            await Task.WhenAny(changed, Task.Delay(deadline - time.GetUtcNow(), time, ct));
            changed = store.Changed(id);
            items = await Load();
        }
        // 長輪詢期間可能有變化：重新讀這一場
        _s = await stages.GetAsync(id, null, ct);
        var humans = await db.StageHumans.AsNoTracking().Where(h => h.StageId == id).ToDictionaryAsync(h => h.Id, ct);
        var roles = _s.Roles.OrderBy(r => r.Position).ToList();
        var colors = roles.ToDictionary(r => r.RoleId, r => r.Role.Color);
        var myHuman = humans.Values.FirstOrDefault(h => h.ExternalId == _inv.HumanExternalId);
        var last = await db.StageMessages.Where(m => m.StageId == id).MaxAsync(m => (int?)m.Seq, ct) ?? 0;
        var list = items.Select(m => new GuestMessageDto(m.Seq, m.Kind,
            m.Kind == MessageKind.Narration ? "旁白" : m.Kind == MessageKind.Human && m.HumanId != null && humans.TryGetValue(m.HumanId.Value, out var h) ? h.Name : m.SpeakerName,
            m.Kind == MessageKind.Role ? m.RoleId : null, m.RoleId is { } rid && colors.TryGetValue(rid, out var c) ? c : null,
            myHuman != null && m.HumanId == myHuman.Id, m.RetractedAt != null ? "" : m.Text, m.RetractedAt != null, m.CreatedAt,
            m.RetractedAt != null ? [] : ImageIdList.Parse(m.ImageIds))).ToList();
        var mine = MyRole;
        GuestPrivateDto? priv = null;
        if (mine != null)
        {
            var thoughts = await db.Thoughts.AsNoTracking().Where(t => t.StageId == id && t.RoleId == mine.RoleId).OrderBy(t => t.Id).Select(t => new GuestTextDto(t.Text, false, t.CreatedAt)).ToListAsync(ct);
            var whispers = await db.StageWhispers.AsNoTracking().Where(w => w.StageId == id && w.InviteId == _inv.Id).OrderBy(w => w.Id).Select(w => new GuestTextDto(w.Text, w.Once, w.CreatedAt)).ToListAsync(ct);
            var docs = _s.Documents.OrderBy(d => d.Position).Where(d => d.VisibleToAll || d.VisibleRoleIdList().Contains(mine.RoleId))
                .Select(d => new GuestDocDto(d.Title, d.Text, ImageIdList.Parse(d.ImageIds))).ToList();
            priv = new GuestPrivateDto(mine.Role.Persona, mine.Role.Skills, mine.Role.Style, mine.Role.Memory, mine.Brief, docs, thoughts, whispers);
        }
        var me = new GuestMeDto(Observer ? "observer" : "participant", _inv.Name, mine?.RoleId, mine?.Role.Name, mine?.Role.Color, Observer ? null : _inv.HumanExternalId);
        return new GuestViewDto(_s.Id, _s.Name, _s.Topic, _s.Status, _s.Spectate, me,
            roles.Select(r => new StageRoleDto(r.RoleId, r.Role.Name, r.Role.Color, r.Muted)).ToList(),
            list, items.Count > 0 ? items[^1].Seq : Math.Min(after, last), StageMapper.Activity(engine, id), priv, _s.LimitMinutes, _s.StartedAt);
    }

    /// <summary>參與者正在輸入：角色先等一下再開口。</summary>
    [HttpPost("typing")]
    public IActionResult Typing()
    {
        if (!Observer) engine.Typing(_s.Id);
        return NoContent();
    }

    /// <summary>參與者發言。</summary>
    [HttpPost("messages")]
    public async Task<IActionResult> Post(PostGuestMessageRequest req, CancellationToken ct)
    {
        if (Observer) throw new StageException(403, "observer", "觀察員不能在公開面板發言，可以對角色耳語");
        if (_s.Status != StageStatus.Open) throw new StageException(409, "stage_ended", "這場已經結束");
        await stages.PostHumanAsync(_s, new HumanInput(_inv.HumanExternalId, _inv.Name), req.Text, req.ExternalId, ct, req.ImageIds);
        return NoContent();
    }

    /// <summary>參與者收回自己的訊息。</summary>
    [HttpPost("messages/{seq:int}/retract")]
    public async Task<IActionResult> Retract(int seq, CancellationToken ct)
    {
        var human = _s.Humans.FirstOrDefault(h => h.ExternalId == _inv.HumanExternalId);
        var m = await db.StageMessages.FirstOrDefaultAsync(x => x.StageId == _s.Id && x.Seq == seq, ct);
        if (Observer || human == null || m == null || m.HumanId != human.Id) throw new StageException(404, "message_not_found", "找不到這則訊息");
        await stages.RetractAsync(_s.Id, m, ct);
        return NoContent();
    }

    [HttpPost("images")]
    public async Task<ImageDto> UploadImage(ImageUploadRequest req, CancellationToken ct)
    {
        if (Observer) throw new StageException(403, "observer", "觀察員不能附圖");
        return new ImageDto((await stages.UploadImageAsync(_s.Id, req.Data, ct)).Id);
    }

    /// <summary>公開訊息的附圖；觀察員另外拿得到角色看得到的資料附圖。</summary>
    [HttpGet("images/{imageId:long}")]
    public async Task<IActionResult> Image(long imageId, CancellationToken ct)
    {
        var key = imageId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var pub = (await db.StageMessages.AsNoTracking().Where(m => m.StageId == _s.Id && !m.HostOnly && m.RetractedAt == null && m.ImageIds != null && m.ImageIds.Contains(key))
            .Select(m => m.ImageIds).ToListAsync(ct)).Any(x => ImageIdList.Parse(x).Contains(imageId));
        var doc = MyRole is { } mine && _s.Documents.Any(d => (d.VisibleToAll || d.VisibleRoleIdList().Contains(mine.RoleId)) && ImageIdList.Parse(d.ImageIds).Contains(imageId));
        var img = await db.StageImages.AsNoTracking().FirstOrDefaultAsync(i => i.Id == imageId && i.StageId == _s.Id, ct);
        return img == null || !(pub || doc) ? ApiProblem.NotFound("image_not_found", "找不到這張圖") : File(img.Data, img.MediaType);
    }

    /// <summary>觀察員對他代表的角色耳語。</summary>
    [HttpPost("whisper")]
    public async Task<IActionResult> Whisper(WhisperRequest req, CancellationToken ct)
    {
        if (!Observer) throw new StageException(403, "not_observer", "只有觀察員可以耳語");
        await invites.WhisperAsync(_s, _inv, req.Text, req.Once, ct);
        return NoContent();
    }
}
