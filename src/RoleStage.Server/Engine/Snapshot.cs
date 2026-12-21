using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Engine;

public sealed record SRole(int Id, string Name, string[] Aliases, string Color, string Tier,
    string Persona, string Skills, string Memory, string Style, string Brief, bool Muted, string[]? PendingWhispers = null,
    string Hours = "", bool Away = false)
{
    /// <summary>觀察員「只影響下一次發言」的耳語。</summary>
    public string[] Whispers => PendingWhispers ?? [];
}

public sealed record SHuman(int Id, string ExternalId, string Name, string Identity, bool Present);

public sealed record SMsg(long Id, int Seq, MessageKind Kind, int? HumanId, int? RoleId, string Name, string Text,
    bool HostOnly, DateTime At, bool Retracted, int[] RetractSeenBy, bool Puppet = false, long[]? Imgs = null)
{
    public long[] Images => Imgs ?? [];
    public bool IsHuman => Kind == MessageKind.Human;
    /// <summary>成品裡 who==='sys' 的訊息：旁白與系統訊息。</summary>
    public bool IsSys => Kind is MessageKind.Narration or MessageKind.System;
    public bool IsNarr => Kind == MessageKind.Narration;
    /// <summary>成品裡的 who：人類以 h 開頭、角色以 r 開頭、旁白與系統都是 sys。</summary>
    public string Who => Kind switch
    {
        MessageKind.Human => "h" + HumanId,
        MessageKind.Role => "r" + RoleId,
        _ => "sys",
    };
}

public sealed record SDoc(string Title, string Text, bool All, int[] Vis, long[]? Imgs = null)
{
    public long[] Images => Imgs ?? [];
}

/// <summary>成品的 att：這次隨附給某個角色的圖片（編號 → 第幾張，從 1 開始）。</summary>
public sealed record Att(Dictionary<long, int> Map, List<long> Ids)
{
    public static readonly Att None = new([], []);
}

public sealed record SThought(int RoleId, string Text, DateTime At);

public sealed record SSelf(int RoleId, int P, string View, string Need, DateTime At);

/// <summary>組提示與輪流發言用的一場對話的狀態（讀進記憶體的快照）。</summary>
public sealed class StageSnapshot
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public string Topic { get; init; } = "";
    public StageStatus Status { get; init; }
    public int MaxTurns { get; init; } = 8;
    /// <summary>接到哪個外部平台（None 是 RoleStage 自己的聊天室）。</summary>
    public StageChannel Channel { get; init; }
    public int QuietSeconds { get; init; } = 4;
    public bool ThoughtsOn { get; init; } = true;
    /// <summary>主持方旁觀（不在場）。</summary>
    public bool Spectate { get; init; }
    public bool ThinkLite { get; init; }
    public string Goal { get; init; } = "";
    public bool GoalAuto { get; init; }
    public string? GoalState { get; init; }
    public string? RecapText { get; init; }
    public int RecapUpto { get; init; }
    public int LimitMinutes { get; init; }
    public DateTime? StartedAt { get; init; }
    public int? AiProviderId { get; init; }
    public string? HostExternalId { get; init; }
    public DateTime UpdatedAt { get; init; }
    public List<SRole> Roles { get; set; } = [];
    public List<SHuman> Humans { get; init; } = [];
    public List<SMsg> Messages { get; init; } = [];
    public List<SDoc> Docs { get; init; } = [];
    public List<SThought> Thoughts { get; init; } = [];
    public List<SSelf> SelfChecks { get; init; } = [];
    /// <summary>上一輪想開口但沒輪到的角色（執行期狀態）。</summary>
    public List<int> Hands { get; set; } = [];
    public DateTime Now { get; init; }

    public SRole? Role(int? id) => id == null ? null : Roles.FirstOrDefault(r => r.Id == id);

    public SHuman? Human(int? id) => id == null ? null : Humans.FirstOrDefault(h => h.Id == id);

    /// <summary>在場的真人；沒有任何真人時視為一位「主持人」（成品的預設稱呼）。</summary>
    public List<string> HumanLabels()
    {
        var names = Humans.Where(h => h.Present).Select(h => h.Name).Where(n => n.Length > 0).Distinct().ToList();
        return names.Count > 0 ? names : ["主持人"];
    }

    public string HumanName(SMsg m) => Human(m.HumanId)?.Name is { Length: > 0 } n ? n : (m.Name.Length > 0 ? m.Name : "主持人");

    public static async Task<StageSnapshot?> LoadAsync(RoleStageDb db, int stageId, DateTime now, CancellationToken ct)
    {
        var s = await db.Stages.AsNoTracking()
            .Include(x => x.Roles).ThenInclude(x => x.Role)
            .Include(x => x.Humans)
            .Include(x => x.Documents)
            .AsSplitQuery()
            .FirstOrDefaultAsync(x => x.Id == stageId, ct);
        if (s == null) return null;
        var msgs = await db.StageMessages.AsNoTracking().Where(m => m.StageId == stageId).OrderBy(m => m.Seq).ToListAsync(ct);
        var thoughts = await db.Thoughts.AsNoTracking().Where(t => t.StageId == stageId).OrderBy(t => t.Id).ToListAsync(ct);
        var selfs = await db.SelfChecks.AsNoTracking().Where(t => t.StageId == stageId).OrderBy(t => t.Id).ToListAsync(ct);
        return new StageSnapshot
        {
            Id = s.Id,
            Name = s.Name,
            Topic = s.Topic,
            Status = s.Status,
            MaxTurns = s.MaxTurns,
            Channel = s.Channel,
            QuietSeconds = s.QuietSeconds,
            ThoughtsOn = s.ThoughtsOn,
            Spectate = s.Spectate,
            ThinkLite = s.ThinkLite,
            Goal = s.Goal,
            GoalAuto = s.GoalAuto,
            GoalState = s.GoalState,
            RecapText = s.RecapText,
            RecapUpto = s.RecapUpto,
            LimitMinutes = s.LimitMinutes,
            StartedAt = s.StartedAt,
            AiProviderId = s.AiProviderId,
            HostExternalId = s.HostExternalId,
            UpdatedAt = s.UpdatedAt,
            Roles = s.Roles.OrderBy(r => r.Position).ThenBy(r => r.Id).Select(r => new SRole(r.RoleId, r.Role.Name, r.Role.AliasList().ToArray(),
                r.Role.Color, r.Role.Tier, r.Role.Persona, r.Role.Skills, r.Role.Memory, r.Role.Style, r.Brief, r.Muted,
                r.Whispers.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), r.Role.ReplyHours)).ToList(),
            Humans = s.Humans.OrderBy(h => h.Id).Select(h => new SHuman(h.Id, h.ExternalId, h.Name, h.Identity, h.Present)).ToList(),
            Docs = s.Documents.OrderBy(d => d.Position).ThenBy(d => d.Id).Select(d => new SDoc(d.Title, d.Text, d.VisibleToAll, d.VisibleRoleIdList().ToArray(), ImageIdList.Parse(d.ImageIds))).ToList(),
            Messages = msgs.Select(m => new SMsg(m.Id, m.Seq, m.Kind, m.HumanId, m.RoleId, m.SpeakerName, m.Text, m.HostOnly, m.CreatedAt,
                m.RetractedAt != null, (m.RetractSeenBy ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray(), m.Puppet, ImageIdList.Parse(m.ImageIds))).ToList(),
            Thoughts = thoughts.Select(t => new SThought(t.RoleId, t.Text, t.CreatedAt)).ToList(),
            SelfChecks = selfs.Select(x => new SSelf(x.RoleId, x.Progress, x.View, x.Need, x.CreatedAt)).ToList(),
            Now = now,
        };
    }
}
