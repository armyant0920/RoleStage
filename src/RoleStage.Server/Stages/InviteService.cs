using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Stages;

/// <summary>
/// 邀請連結（成品受試模式的 RoleStage 版本）：主持人產生連結給別人，對方用瀏覽器打開就能加入這一場。
/// 參與者以真人身分發言，只看得到公開內容；觀察員代表一個角色，看得到他的私密內容，可以對他耳語。
/// 私密內容只在伺服器組裝，參與者的瀏覽器拿不到。
/// </summary>
public sealed class InviteService(RoleStageDb db, StageService stages, StageStore store, TimeProvider time)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public async Task<(StageInvite Invite, string Token)> CreateAsync(Stage s, InviteKind kind, int? roleId, string? name, CancellationToken ct)
    {
        if (kind == InviteKind.Observer && (roleId == null || s.Roles.All(r => r.RoleId != roleId)))
            throw new StageException(400, "role_required", "觀察員要選一個這場的角色");
        if (kind == InviteKind.Participant && s.Spectate)
            throw new StageException(409, "spectate", "主持方旁觀的場次沒有真人參與，不能邀請參與者；先在場景設定取消「主持方旁觀」");
        var token = NewToken();
        var inv = new StageInvite
        {
            StageId = s.Id, Kind = kind, RoleId = kind == InviteKind.Observer ? roleId : null, TokenHash = Secrets.HashKey(token), CreatedAt = Now,
            Name = TextUtil.Clip((name ?? "").Trim() is { Length: > 0 } n ? n : kind == InviteKind.Observer ? "觀察員" : "參與者", 64),
        };
        db.StageInvites.Add(inv);
        await db.SaveChangesAsync(ct);
        return (inv, token);
    }

    public async Task<StageInvite?> FindAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = Secrets.HashKey(token);
        var inv = await db.StageInvites.FirstOrDefaultAsync(i => i.TokenHash == hash, ct);
        return inv == null || inv.RevokedAt != null || !await db.Stages.AnyAsync(s => s.Id == inv.StageId, ct) ? null : inv;
    }

    /// <summary>加入：參與者成為這場的真人（同一個連結再打開是同一個人）。傳回要加進登入 Cookie 的宣告。</summary>
    public async Task<Claim> JoinAsync(StageInvite inv, string? name, CancellationToken ct)
    {
        var n = TextUtil.Clip((name ?? "").Trim(), 64);
        if (n.Length > 0) inv.Name = n;
        inv.JoinedAt ??= Now;
        inv.LastSeenAt = Now;
        await db.SaveChangesAsync(ct);
        if (inv.Kind == InviteKind.Participant)
        {
            var s = await stages.GetAsync(inv.StageId, null, ct);
            var first = s.Humans.All(h => h.ExternalId != inv.HumanExternalId);
            await stages.UpsertHumanAsync(s, new HumanInput(inv.HumanExternalId, inv.Name), ct);
            if (first) await stages.SysAsync(s.Id, inv.Name + " 以邀請連結加入", ct);
        }
        return new Claim(AuthNames.GuestClaim, inv.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>這個登入在這一場的邀請（撤銷了就沒有）。</summary>
    public async Task<StageInvite?> ForUserAsync(ClaimsPrincipal u, int stageId, CancellationToken ct)
    {
        var ids = u.FindAll(AuthNames.GuestClaim).Select(c => long.TryParse(c.Value, out var v) ? v : 0).Where(v => v > 0).ToList();
        if (ids.Count == 0) return null;
        var inv = await db.StageInvites.FirstOrDefaultAsync(i => ids.Contains(i.Id) && i.StageId == stageId && i.RevokedAt == null, ct);
        if (inv != null && (inv.LastSeenAt == null || Now - inv.LastSeenAt > TimeSpan.FromSeconds(30)))
        {
            inv.LastSeenAt = Now;
            await db.SaveChangesAsync(ct);
        }
        return inv;
    }

    public async Task RevokeAsync(Stage s, long inviteId, CancellationToken ct)
    {
        var inv = await db.StageInvites.FirstOrDefaultAsync(i => i.Id == inviteId && i.StageId == s.Id, ct) ?? throw new StageException(404, "invite_not_found", "找不到這個邀請");
        if (inv.RevokedAt != null) return;
        inv.RevokedAt = Now;
        if (inv.Kind == InviteKind.Participant && s.Humans.FirstOrDefault(h => h.ExternalId == inv.HumanExternalId) is { } h) h.Present = false;
        await db.SaveChangesAsync(ct);
        store.Pulse(s.Id);
    }

    /// <summary>
    /// 觀察員耳語（成品的 handleWhispers）：once 只影響這個角色的下一次發言；否則接在私下交代後面，之後都記得。
    /// 只有主持人看得到的系統訊息記下這件事。
    /// </summary>
    public async Task<StageWhisper> WhisperAsync(Stage s, StageInvite inv, string text, bool once, CancellationToken ct)
    {
        var sr = s.Roles.FirstOrDefault(r => r.RoleId == inv.RoleId) ?? throw new StageException(404, "role_not_in_stage", "這個角色已經不在這場對話中");
        text = TextUtil.Clip((text ?? "").Replace('\n', ' ').Trim(), 500);
        if (text.Length == 0) throw new StageException(400, "text_required", "耳語不能是空的");
        if (s.Status != StageStatus.Open) throw new StageException(409, "stage_ended", "這場已經結束");
        if (once) sr.Whispers = (sr.Whispers.Length > 0 ? sr.Whispers + "\n" : "") + text;
        else sr.Brief = TextUtil.Clip((sr.Brief + "\n" + text).Trim(), 3000);
        var w = new StageWhisper { StageId = s.Id, RoleId = sr.RoleId, InviteId = inv.Id, Text = text, Once = once, CreatedAt = Now };
        db.StageWhispers.Add(w);
        await stages.SaveAsync(s, ct);
        await stages.SysAsync(s.Id, inv.Name + " 對 " + sr.Role.Name + " 耳語" + (once ? "（只影響下一次發言）" : "（之後都記得）") + "：" + text, ct);
        return w;
    }
}
