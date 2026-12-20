using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

/// <summary>操作失敗的原因（給 API 轉成 problem+json，給頁面顯示）。</summary>
public sealed class StageException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public sealed record HumanInput(string ExternalId, string Name, string? Identity = null);

/// <summary>場次的建立、設定與訊息。API 與主持頁共用。</summary>
public sealed class StageService(RoleStageDb db, StageStore store, StageEngine engine, TimeProvider time)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public static StageException NotFound() => new(404, "stage_not_found", "找不到這場對話");

    public async Task<Stage> GetAsync(int id, int? clientId, CancellationToken ct)
    {
        var s = await db.Stages.Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).Include(x => x.Documents)
            .AsSplitQuery().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw NotFound();
        // 用戶端只能操作自己建立的場次；不透露別人的場次是否存在
        if (clientId != null && s.ClientId != clientId) throw NotFound();
        return s;
    }

    public async Task<Stage> CreateAsync(int? clientId, string name, string? topic, string? externalRef, IEnumerable<int> roleIds, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) name = "新的對話";
        if (externalRef != null && await db.Stages.AnyAsync(x => x.ClientId == clientId && x.ExternalRef == externalRef, ct))
            throw new StageException(409, "stage_exists", "這個 externalRef 已經有一場對話");
        var s = new Stage
        {
            ClientId = clientId, Name = TextUtil.Clip(name, 100), Topic = topic?.Trim() ?? "", ExternalRef = externalRef,
            CreatedAt = Now, UpdatedAt = Now,
        };
        db.Stages.Add(s);
        await db.SaveChangesAsync(ct);
        foreach (var rid in roleIds.Distinct()) await AddRoleAsync(s, rid, announce: false, ct);
        return s;
    }

    public async Task AddRoleAsync(Stage s, int roleId, bool announce, CancellationToken ct)
    {
        if (s.Roles.Any(r => r.RoleId == roleId)) return;
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct) ?? throw new StageException(404, "role_not_found", $"找不到角色 {roleId}");
        var sr = new StageRole { StageId = s.Id, RoleId = role.Id, Role = role, Position = s.Roles.Count == 0 ? 0 : s.Roles.Max(x => x.Position) + 1, JoinedAt = Now };
        s.Roles.Add(sr);
        Touch(s);
        await db.SaveChangesAsync(ct);
        if (announce) await SysAsync(s.Id, role.Name + " 加入了對話", ct);
    }

    public async Task RemoveRoleAsync(Stage s, int roleId, CancellationToken ct)
    {
        var sr = s.Roles.FirstOrDefault(r => r.RoleId == roleId) ?? throw new StageException(404, "role_not_in_stage", "這個角色不在這場對話中");
        s.Roles.Remove(sr);
        db.StageRoles.Remove(sr);
        Touch(s);
        await db.SaveChangesAsync(ct);
        await SysAsync(s.Id, sr.Role.Name + " 離開了對話", ct);
    }

    private void Touch(Stage s) => s.UpdatedAt = Now;

    public async Task SaveAsync(Stage s, CancellationToken ct)
    {
        Touch(s);
        await db.SaveChangesAsync(ct);
        store.Pulse(s.Id);
    }

    private Task SysAsync(int stageId, string text, CancellationToken ct)
        => store.AddMessageAsync(db, new StageMessage { StageId = stageId, Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統", Text = text }, ct);

    public async Task<StageHuman> UpsertHumanAsync(Stage s, HumanInput h, CancellationToken ct)
    {
        var ext = (h.ExternalId ?? "").Trim();
        if (ext.Length == 0) throw new StageException(400, "human_required", "需要真人的 externalId");
        var name = TextUtil.Clip((h.Name ?? "").Trim(), 64);
        var x = s.Humans.FirstOrDefault(y => y.ExternalId == ext);
        if (x == null)
        {
            x = new StageHuman { StageId = s.Id, ExternalId = TextUtil.Clip(ext, 100), Name = name.Length > 0 ? name : "使用者", CreatedAt = Now };
            s.Humans.Add(x);
        }
        else if (name.Length > 0)
        {
            x.Name = name;
        }
        x.Present = true;
        if (h.Identity != null) x.Identity = TextUtil.Clip(h.Identity.Trim(), 300);
        Touch(s);
        await db.SaveChangesAsync(ct);
        return x;
    }

    /// <summary>真人在公開面板上說話。重複的 externalId 只記一次（傳回 false）。</summary>
    public async Task<(StageMessage Message, bool Created)> PostHumanAsync(Stage s, HumanInput h, string text, string? externalId, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new StageException(400, "text_required", "訊息不能是空的");
        if (externalId != null)
        {
            var dup = await db.StageMessages.FirstOrDefaultAsync(m => m.StageId == s.Id && m.ExternalId == externalId, ct);
            if (dup != null) return (dup, false);
        }
        var human = await UpsertHumanAsync(s, h, ct);
        if (s.LimitMinutes > 0 && s.StartedAt == null) { s.StartedAt = Now; await db.SaveChangesAsync(ct); }
        var m = await store.AddMessageAsync(db, new StageMessage
        {
            StageId = s.Id, Kind = MessageKind.Human, HumanId = human.Id, SpeakerName = human.Name, Text = TextUtil.Clip(text, 4000), ExternalId = externalId,
        }, ct);
        if (s.Status == StageStatus.Open) engine.OnPublicInput(s.Id);
        return (m, true);
    }

    /// <summary>旁白（公開，不屬於任何人）。</summary>
    public async Task<StageMessage> NarrateAsync(Stage s, string text, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new StageException(400, "text_required", "旁白不能是空的");
        var m = await store.AddMessageAsync(db, new StageMessage { StageId = s.Id, Kind = MessageKind.Narration, SpeakerName = "旁白", Text = TextUtil.Clip(text, 4000) }, ct);
        if (s.Status == StageStatus.Open) engine.OnPublicInput(s.Id);
        return m;
    }

    /// <summary>主持人代替角色發言：其他人看不出是代打，角色之後也會當成自己說過的。</summary>
    public async Task<StageMessage> PuppetAsync(Stage s, int roleId, string text, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        var sr = s.Roles.FirstOrDefault(r => r.RoleId == roleId) ?? throw new StageException(404, "role_not_in_stage", "這個角色不在這場對話中");
        if (text.Length == 0) throw new StageException(400, "text_required", "訊息不能是空的");
        var m = await store.AddMessageAsync(db, new StageMessage
        {
            StageId = s.Id, Kind = MessageKind.Role, RoleId = roleId, SpeakerName = sr.Role.Name, Text = TextUtil.Clip(text, 1500), Puppet = true,
        }, ct);
        if (s.Status == StageStatus.Open) engine.OnPublicInput(s.Id);
        return m;
    }

    /// <summary>
    /// 收回訊息。收回前已經被問過的角色記得原文（在自己的私有區塊看到），其他角色只看到「收回了一則訊息」。
    /// </summary>
    public async Task RetractAsync(int stageId, StageMessage m, CancellationToken ct)
    {
        if (m.RetractedAt != null) return;
        var seen = await db.PromptLogs.Where(p => p.StageId == stageId && p.Purpose == PromptPurpose.Role && p.RoleId != null && p.CreatedAt > m.CreatedAt)
            .Select(p => p.RoleId!.Value).Distinct().ToListAsync(ct);
        m.RetractedAt = Now;
        m.RetractSeenBy = string.Join(",", seen);
        await db.SaveChangesAsync(ct);
        store.Pulse(stageId);
    }

    public async Task SetStatusAsync(Stage s, StageStatus status, CancellationToken ct)
    {
        if (s.Status == status) return;
        s.Status = status;
        if (status == StageStatus.Open) { s.StartedAt = null; }
        await SaveAsync(s, ct);
        if (status == StageStatus.Ended) engine.Pause(s.Id);
        await SysAsync(s.Id, status == StageStatus.Ended ? "對話已結束" : "重新開始對話", ct);
    }

    /// <summary>刪除就是真的刪：訊息、內心獨白、自評、送出紀錄一起刪除。</summary>
    public async Task DeleteAsync(Stage s, CancellationToken ct)
    {
        engine.Pause(s.Id);
        await db.PromptLogs.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        await db.Thoughts.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        await db.SelfChecks.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        await db.StageMessages.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        db.Stages.Remove(s);
        await db.SaveChangesAsync(ct);
        store.Pulse(s.Id);
    }
}
