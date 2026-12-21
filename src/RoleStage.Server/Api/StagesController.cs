using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Api;

public static class StageMapper
{
    public static StageActivityDto Activity(StageEngine engine, int stageId)
    {
        var st = engine.State(stageId);
        lock (st.Sync) return new StageActivityDto(st.Busy, st.Paused, st.WaitingHuman, st.Thinking.ToArray(), st.Judging);
    }

    public static StageDto ToDto(Stage s, StageEngine engine) => new(
        s.Id, s.Name, s.Topic, s.Status, s.ExternalRef, s.HostExternalId, s.MaxTurns, s.QuietSeconds,
        s.Roles.OrderBy(r => r.Position).Select(r => new StageRoleDto(r.RoleId, r.Role.Name, r.Role.Color, r.Muted)).ToList(),
        s.Humans.OrderBy(h => h.Id).Select(h => new StageHumanDto(h.ExternalId, h.Name, h.Identity, h.Present)).ToList(),
        Activity(engine, s.Id), s.CreatedAt, s.UpdatedAt);

    public static SpeakerDto Speaker(StageMessage m, IReadOnlyDictionary<int, StageHuman> humans) => m.Kind switch
    {
        MessageKind.Human => new SpeakerDto("human", null, m.HumanId is int h && humans.TryGetValue(h, out var x) ? x.ExternalId : null,
            m.HumanId is int h2 && humans.TryGetValue(h2, out var y) ? y.Name : m.SpeakerName),
        MessageKind.Role => new SpeakerDto("role", m.RoleId, null, m.SpeakerName),
        MessageKind.Narration => new SpeakerDto("narration", null, null, "旁白"),
        _ => new SpeakerDto("system", null, null, "系統"),
    };

    /// <summary>給用戶端的公開訊息：收回的訊息不含原文。</summary>
    public static MessageDto Public(StageMessage m, IReadOnlyDictionary<int, StageHuman> humans)
        => new(m.Seq, m.Kind, Speaker(m, humans), m.RetractedAt != null ? "" : m.Text, m.RetractedAt != null, m.ExternalId, m.CreatedAt,
            m.RetractedAt != null ? [] : ImageIdList.Parse(m.ImageIds));
}

/// <summary>角色庫（唯讀）。用戶端只拿得到名字與顏色，拿不到角色設定。</summary>
[ApiController]
[Route("api/roles")]
[Authorize(Policy = AuthNames.ClientPolicy)]
public sealed class RolesController(RoleStageDb db) : ControllerBase
{
    /// <summary>可以加入對話的角色。</summary>
    [HttpGet]
    public async Task<List<RoleSummaryDto>> List(CancellationToken ct)
        => (await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct))
            .Select(r => new RoleSummaryDto(r.Id, r.Key, r.Name, r.AliasList().ToArray(), r.Color)).ToList();
}

/// <summary>對話場次。用戶端只看得到、只能操作自己建立的場次。</summary>
[ApiController]
[Route("api/stages")]
[Authorize(Policy = AuthNames.ClientPolicy)]
public sealed class StagesController(RoleStageDb db, StageService stages, StageEngine engine, StageStore store, HostLinks links, TimeProvider time) : ControllerBase
{
    private int ClientId => User.ClientId()!.Value;

    private static ObjectResult Problem(StageException e) => ApiProblem.Create(e.Status, e.Code, e.Message);

    private async Task<ActionResult<T>> Run<T>(Func<Task<T>> f)
    {
        try { return await f(); }
        catch (StageException e) { return Problem(e); }
    }

    /// <summary>和 Run 相同，但用指定的狀態碼回傳（例如 201、202）。</summary>
    private async Task<ActionResult<T>> RunWith<T>(Func<Task<(int Status, T Value)>> f)
    {
        try
        {
            var (status, value) = await f();
            return new ObjectResult(value) { StatusCode = status };
        }
        catch (StageException e) { return Problem(e); }
    }

    private async Task<IActionResult> RunNo(Func<Task> f)
    {
        try { await f(); return NoContent(); }
        catch (StageException e) { return Problem(e); }
    }

    /// <summary>建立一場對話。</summary>
    [HttpPost]
    [ProducesResponseType<StageDto>(StatusCodes.Status201Created)]
    public Task<ActionResult<StageDto>> Create(CreateStageRequest req, CancellationToken ct) => RunWith(async () =>
    {
        var s = await stages.CreateAsync(ClientId, req.Name ?? "", req.Topic, req.ExternalRef, req.RoleIds, ct);
        s.HostExternalId = req.HostExternalId;
        if (req.MaxTurns != null) s.MaxTurns = req.MaxTurns.Value;
        if (req.QuietSeconds != null) s.QuietSeconds = req.QuietSeconds.Value;
        if (req.Pacing != null) s.Pacing = req.Pacing.Value;
        await stages.SaveAsync(s, ct);
        foreach (var h in req.Humans)
        {
            var x = await stages.UpsertHumanAsync(s, new HumanInput(h.ExternalId, h.Name ?? "", h.Identity), ct);
            if (h.Present == false) { x.Present = false; await stages.SaveAsync(s, ct); }
        }
        s = await stages.GetAsync(s.Id, ClientId, ct);
        return (201, StageMapper.ToDto(s, engine));
    });

    /// <summary>這個用戶端的場次；可用 externalRef 查詢。</summary>
    [HttpGet]
    public async Task<List<StageDto>> List([FromQuery] string? externalRef, CancellationToken ct)
    {
        var q = db.Stages.Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).AsSplitQuery().Where(x => x.ClientId == ClientId);
        if (externalRef != null) q = q.Where(x => x.ExternalRef == externalRef);
        return (await q.OrderByDescending(x => x.UpdatedAt).Take(200).ToListAsync(ct)).Select(s => StageMapper.ToDto(s, engine)).ToList();
    }

    [HttpGet("{id:int}")]
    public Task<ActionResult<StageDto>> Get(int id, CancellationToken ct)
        => Run(async () => StageMapper.ToDto(await stages.GetAsync(id, ClientId, ct), engine));

    /// <summary>修改名稱、場景、續聊輪數、安靜秒數、狀態（Open／Ended）。</summary>
    [HttpPatch("{id:int}")]
    public Task<ActionResult<StageDto>> Update(int id, UpdateStageRequest req, CancellationToken ct) => Run(async () =>
    {
        var s = await stages.GetAsync(id, ClientId, ct);
        if (req.Name != null) s.Name = TextUtil.Clip(req.Name.Trim(), 100);
        if (req.Topic != null) s.Topic = req.Topic.Trim();
        if (req.MaxTurns != null) s.MaxTurns = req.MaxTurns.Value;
        if (req.QuietSeconds != null) s.QuietSeconds = req.QuietSeconds.Value;
        if (req.Pacing != null) s.Pacing = req.Pacing.Value;
        if (req.HostExternalId != null) s.HostExternalId = req.HostExternalId.Length > 0 ? req.HostExternalId : null;
        await stages.SaveAsync(s, ct);
        if (req.Status != null) await stages.SetStatusAsync(s, req.Status.Value, ct);
        return StageMapper.ToDto(s, engine);
    });

    /// <summary>刪除場次：訊息、私密內容與送出紀錄一起刪除。</summary>
    [HttpDelete("{id:int}")]
    public Task<IActionResult> Delete(int id, CancellationToken ct)
        => RunNo(async () => await stages.DeleteAsync(await stages.GetAsync(id, ClientId, ct), ct));

    /// <summary>加入角色。</summary>
    [HttpPost("{id:int}/roles")]
    public Task<ActionResult<StageDto>> AddRole(int id, AddRoleRequest req, CancellationToken ct) => Run(async () =>
    {
        var s = await stages.GetAsync(id, ClientId, ct);
        await stages.AddRoleAsync(s, req.RoleId, announce: true, ct);
        return StageMapper.ToDto(s, engine);
    });

    /// <summary>移出角色。</summary>
    [HttpDelete("{id:int}/roles/{roleId:int}")]
    public Task<IActionResult> RemoveRole(int id, int roleId, CancellationToken ct)
        => RunNo(async () => await stages.RemoveRoleAsync(await stages.GetAsync(id, ClientId, ct), roleId, ct));

    /// <summary>新增或更新一位真人（名稱、身分、是否在場）。</summary>
    [HttpPut("{id:int}/humans/{externalId}")]
    public Task<ActionResult<StageDto>> PutHuman(int id, string externalId, HumanDto req, CancellationToken ct) => Run(async () =>
    {
        var s = await stages.GetAsync(id, ClientId, ct);
        var h = await stages.UpsertHumanAsync(s, new HumanInput(externalId, req.Name ?? "", req.Identity), ct);
        if (req.Present == false) { h.Present = false; await stages.SaveAsync(s, ct); }
        return StageMapper.ToDto(s, engine);
    });

    /// <summary>真人說了一句話：新訊息回 202，同一個 externalId 重複送出回 200（只記一次）。角色會在背景決定要不要回應；回應用 GET messages 取得。</summary>
    [HttpPost("{id:int}/messages")]
    [ProducesResponseType<MessageDto>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<MessageDto>(StatusCodes.Status200OK)]
    public Task<ActionResult<MessageDto>> Post(int id, PostMessageRequest req, CancellationToken ct) => RunWith(async () =>
    {
        var s = await stages.GetAsync(id, ClientId, ct);
        var (m, created) = await stages.PostHumanAsync(s, new HumanInput(req.Human.ExternalId, req.Human.Name ?? "", req.Human.Identity), req.Text, req.ExternalId, ct, req.ImageIds);
        return (created ? 202 : 200, StageMapper.Public(m, s.Humans.ToDictionary(h => h.Id)));
    });

    /// <summary>
    /// 真人正在輸入（例如用戶端收到「正在輸入」事件時轉送，最多每兩秒一次）：角色先等一下再開口，4.5 秒內有效。
    /// </summary>
    [HttpPost("{id:int}/typing")]
    public Task<IActionResult> Typing(int id, CancellationToken ct) => RunNo(async () =>
    {
        await stages.GetAsync(id, ClientId, ct);
        engine.Typing(id);
    });

    /// <summary>上傳一張附圖，再把拿到的編號放進 POST messages 的 imageIds。</summary>
    [HttpPost("{id:int}/images")]
    [ProducesResponseType<ImageDto>(StatusCodes.Status201Created)]
    public Task<ActionResult<ImageDto>> UploadImage(int id, ImageUploadRequest req, CancellationToken ct) => RunWith(async () =>
    {
        var s = await stages.GetAsync(id, ClientId, ct);
        return (201, new ImageDto((await stages.UploadImageAsync(s.Id, req.Data, ct)).Id));
    });

    /// <summary>取得公開訊息的附圖。資料的附圖是私密內容，用戶端拿不到。</summary>
    [HttpGet("{id:int}/images/{imageId:long}")]
    public async Task<IActionResult> Image(int id, long imageId, CancellationToken ct)
    {
        try { await stages.GetAsync(id, ClientId, ct); }
        catch (StageException e) { return Problem(e); }
        var img = await db.StageImages.AsNoTracking().FirstOrDefaultAsync(i => i.Id == imageId && i.StageId == id, ct);
        var key = imageId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        bool Has(string? list) => ImageIdList.Parse(list).Contains(imageId);
        var inDoc = (await db.StageDocuments.AsNoTracking().Where(d => d.StageId == id && d.ImageIds.Contains(key)).Select(d => d.ImageIds).ToListAsync(ct)).Any(Has);
        var inPublic = (await db.StageMessages.AsNoTracking().Where(m => m.StageId == id && !m.HostOnly && m.RetractedAt == null && m.ImageIds != null && m.ImageIds.Contains(key)).Select(m => m.ImageIds).ToListAsync(ct)).Any(Has);
        if (img == null || (inDoc && !inPublic)) return ApiProblem.NotFound("image_not_found", "找不到這張圖");
        return File(img.Data, img.MediaType);
    }

    /// <summary>收回一則真人訊息（以用戶端的訊息編號指定）。</summary>
    [HttpPost("{id:int}/messages/{externalId}/retract")]
    public Task<IActionResult> Retract(int id, string externalId, CancellationToken ct) => RunNo(async () =>
    {
        var s = await stages.GetAsync(id, ClientId, ct);
        var m = await db.StageMessages.FirstOrDefaultAsync(x => x.StageId == s.Id && x.ExternalId == externalId, ct)
            ?? throw new StageException(404, "message_not_found", "找不到這則訊息");
        await stages.RetractAsync(s.Id, m, ct);
    });

    /// <summary>
    /// 公開訊息（真人、角色、旁白），由舊到新。after＝上次拿到的最後一個 seq；
    /// wait＝最多等幾秒（0–30），沒有新訊息時等到有新訊息或逾時才回應（長輪詢）。
    /// </summary>
    [HttpGet("{id:int}/messages")]
    public async Task<ActionResult<MessagesDto>> Messages(int id, [FromQuery] int after = 0, [FromQuery] int wait = 0, [FromQuery] int limit = 100, CancellationToken ct = default)
    {
        Stage s;
        try { s = await stages.GetAsync(id, ClientId, ct); }
        catch (StageException e) { return Problem(e); }
        limit = Math.Clamp(limit, 1, 500);
        async Task<List<StageMessage>> Load() => await db.StageMessages.AsNoTracking()
            .Where(m => m.StageId == id && m.Seq > after && !m.HostOnly).OrderBy(m => m.Seq).Take(limit).ToListAsync(ct);
        // 長輪詢：等到有新的公開訊息或逾時。只給主持人看的訊息、狀態改變也會喚醒，喚醒後沒有新訊息就繼續等。
        var deadline = time.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(wait, 0, 30));
        var changed = store.Changed(id);
        var items = await Load();
        while (items.Count == 0 && !ct.IsCancellationRequested)
        {
            var left = deadline - time.GetUtcNow();
            if (left <= TimeSpan.Zero) break;
            await Task.WhenAny(changed, Task.Delay(left, time, ct));
            changed = store.Changed(id);
            items = await Load();
        }
        var humans = await db.StageHumans.AsNoTracking().Where(h => h.StageId == id).ToDictionaryAsync(h => h.Id, ct);
        var last = await db.StageMessages.Where(m => m.StageId == id).MaxAsync(m => (int?)m.Seq, ct) ?? 0;
        return new MessagesDto(items.Select(m => StageMapper.Public(m, humans)).ToList(), items.Count > 0 ? items[^1].Seq : Math.Min(after, last), StageMapper.Activity(engine, id));
    }

    /// <summary>
    /// 主持頁的短效連結（10 分鐘）。用瀏覽器打開後，就能在 RoleStage 寫私下交代、看內心獨白與自評。
    /// 私密內容不經過用戶端。
    /// </summary>
    [HttpPost("{id:int}/host-link")]
    public Task<ActionResult<HostLinkDto>> HostLink(int id, HostLinkRequest req, CancellationToken ct) => Run(async () =>
    {
        var s = await stages.GetAsync(id, ClientId, ct);
        if (req.HostExternalId != null) { s.HostExternalId = req.HostExternalId; await stages.SaveAsync(s, ct); }
        var (token, exp) = links.Create(s.Id, req.HostExternalId);
        return new HostLinkDto($"{Request.Scheme}://{Request.Host}/host-enter?t={Uri.EscapeDataString(token)}", exp);
    });
}
