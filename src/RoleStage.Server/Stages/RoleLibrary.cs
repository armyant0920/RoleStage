using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

/// <summary>角色庫與角色包（multi-role-chat-roles v1，和成品共用的交換格式）。</summary>
public sealed class RoleLibrary(RoleStageDb db, TimeProvider time, StageStore store)
{
    public const string PackFormat = "multi-role-chat-roles";
    public static readonly string[] Colors = ["#ff2e7e", "#1673c9", "#d97f00", "#11906c", "#7c4ddb", "#d94a2b", "#0a8fa3", "#5c6b1f"];
    public static readonly string[] Tiers = ["quick", "default", "complex"];

    public static string Normalize(string name) => name.Trim().ToUpperInvariant();

    public static string NewKey() => "r" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>成品的 snapshotRole：存一版人格、技能、發言習慣、記憶（每個角色最多 10 版）。呼叫端負責 SaveChanges。</summary>
    public async Task SnapshotAsync(Role r, string reason, CancellationToken ct)
    {
        if (r.Id == 0) return;
        db.RoleVersions.Add(new RoleVersion
        {
            RoleId = r.Id, Reason = TextUtil.Clip(reason, 120), Persona = r.Persona, Skills = r.Skills, Style = r.Style, Memory = r.Memory,
            CreatedAt = time.GetUtcNow().UtcDateTime,
        });
        var old = await db.RoleVersions.Where(v => v.RoleId == r.Id).OrderByDescending(v => v.Id).Skip(MeetingService.MaxVersions - 1).ToListAsync(ct);
        db.RoleVersions.RemoveRange(old);
    }

    /// <summary>四個會存版本的欄位有沒有不同。</summary>
    public static bool VersionChanged(Role a, string persona, string skills, string style, string memory)
        => a.Persona != persona || a.Skills != skills || a.Style != style || a.Memory != memory;

    /// <summary>還原到某一版；目前的內容先存成一版。</summary>
    public async Task RestoreAsync(Role r, long versionId, CancellationToken ct)
    {
        var v = await db.RoleVersions.FirstOrDefaultAsync(x => x.Id == versionId && x.RoleId == r.Id, ct)
            ?? throw new StageException(404, "version_not_found", "找不到這個版本");
        await SnapshotAsync(r, "還原前", ct);
        (r.Persona, r.Skills, r.Style, r.Memory) = (v.Persona, v.Skills, v.Style, v.Memory);
        await SaveAsync(r, ct);
    }

    public async Task<Role> SaveAsync(Role r, CancellationToken ct)
    {
        r.Name = TextUtil.Clip(r.Name.Trim(), 40);
        if (r.Name.Length == 0) throw new StageException(400, "name_required", "角色需要名字");
        r.NormalizedName = Normalize(r.Name);
        if (!Tiers.Contains(r.Tier)) r.Tier = "default";
        r.Aliases = string.Join("\n", r.AliasList().Select(a => TextUtil.Clip(a, 40)).Distinct().Take(10));
        r.UpdatedAt = time.GetUtcNow().UtcDateTime;
        if (r.Id == 0)
        {
            r.CreatedAt = r.UpdatedAt;
            if (string.IsNullOrEmpty(r.Key)) r.Key = NewKey();
            db.Roles.Add(r);
        }
        await db.SaveChangesAsync(ct);
        return r;
    }

    /// <summary>匯入角色包。同一個 id 的角色更新；名字相同但 id 不同的視為不同角色（照成品）。</summary>

    /// <summary>每個角色參加的場次（編號與是否進行中）。刪除前的確認用。</summary>
    public async Task<Dictionary<int, List<(int StageId, bool Open)>>> StagesOfRolesAsync(CancellationToken ct)
        => (await (from sr in db.StageRoles.AsNoTracking()
                   join st in db.Stages.AsNoTracking() on sr.StageId equals st.Id
                   select new { sr.RoleId, sr.StageId, Open = st.Status == StageStatus.Open }).ToListAsync(ct))
            .GroupBy(x => x.RoleId)
            .ToDictionary(g => g.Key, g => g.Select(x => (x.StageId, x.Open)).ToList());

    /// <summary>每個角色在幾個場次裡（進行中的另外算）。</summary>
    public async Task<Dictionary<int, (int All, int Open)>> StageCountsAsync(CancellationToken ct)
        => (await StagesOfRolesAsync(ct)).ToDictionary(x => x.Key, x => (x.Value.Count, x.Value.Count(y => y.Open)));

    /// <summary>
    /// 刪除角色（成品的「刪除角色」：已發過的訊息保留）。刪除就是真的刪：角色的設定、記憶、版本紀錄、標籤，
    /// 以及在各場次的私下交代、內心獨白、自評、耳語、送出紀錄一起刪掉；以這個角色身分旁觀的邀請撤銷；
    /// 資料的可見名單拿掉這個角色。主持人寫的觀察報告保留（報告上留著當時的名字）。
    /// 回傳刪掉的角色名字與受影響的場次。
    /// </summary>
    public async Task<(List<string> Names, List<int> StageIds)> DeleteAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var roles = await db.Roles.Where(r => ids.Contains(r.Id)).ToListAsync(ct);
        if (roles.Count == 0) return ([], []);
        var rid = roles.Select(r => r.Id).ToList();
        var pairs = await db.StageRoles.Where(x => rid.Contains(x.RoleId)).Select(x => new { x.StageId, x.RoleId }).ToListAsync(ct);
        var stageIds = pairs.Select(x => x.StageId).Distinct().ToList();
        await db.Thoughts.Where(x => rid.Contains(x.RoleId)).ExecuteDeleteAsync(ct);
        await db.SelfChecks.Where(x => rid.Contains(x.RoleId)).ExecuteDeleteAsync(ct);
        await db.StageWhispers.Where(x => rid.Contains(x.RoleId)).ExecuteDeleteAsync(ct);
        await db.PromptLogs.Where(x => x.RoleId != null && rid.Contains(x.RoleId.Value)).ExecuteDeleteAsync(ct);
        await db.StageInvites.Where(x => x.RoleId != null && rid.Contains(x.RoleId.Value)).ExecuteDeleteAsync(ct);
        foreach (var d in await db.StageDocuments.Where(x => x.VisibleRoleIds != "").ToListAsync(ct))
        {
            var keep = d.VisibleRoleIdList().Where(x => !rid.Contains(x)).ToList();
            if (keep.Count != d.VisibleRoleIdList().Count()) d.VisibleRoleIds = string.Join(",", keep);
        }
        // 場次裡的參與（含私下交代）、版本紀錄、標籤由資料庫連帶刪除
        db.Roles.RemoveRange(roles);
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var sid in stageIds)
        {
            await db.Stages.Where(x => x.Id == sid).ExecuteUpdateAsync(x => x.SetProperty(y => y.UpdatedAt, now), ct);
        }
        await db.SaveChangesAsync(ct);
        // 主持人看得到為什麼角色不見了
        foreach (var p in pairs)
            await store.AddMessageAsync(db, new StageMessage { StageId = p.StageId, Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統", Text = roles.First(r => r.Id == p.RoleId).Name + " 已從角色庫刪除，離開了對話" }, ct);
        return (roles.Select(r => r.Name).ToList(), stageIds);
    }

    public static string Export(IEnumerable<Role> roles, bool includeMemory, DateTime now, Func<Role, IEnumerable<string>>? tagsOf = null)
    {
        tagsOf ??= _ => [];
        var o = new JsonObject
        {
            ["format"] = PackFormat,
            ["version"] = 1,
            ["exported"] = now.ToString("yyyy/M/d HH:mm:ss") + " UTC",
            ["roles"] = new JsonArray(roles.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Key, ["name"] = r.Name, ["color"] = r.Color, ["tier"] = r.Tier,
                ["aliases"] = new JsonArray(r.AliasList().Select(a => (JsonNode)a).ToArray()),
                ["persona"] = r.Persona, ["skills"] = r.Skills, ["style"] = r.Style, ["memory"] = includeMemory ? r.Memory : "",
                // RoleStage 加的欄位：成品不認得會略過
                ["tags"] = new JsonArray(tagsOf(r).Select(t => (JsonNode)t).ToArray()),
            }).ToArray()),
        };
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
