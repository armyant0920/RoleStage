using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

/// <summary>角色庫與角色包（multi-role-chat-roles v1，和成品共用的交換格式）。</summary>
public sealed class RoleLibrary(RoleStageDb db, TimeProvider time)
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

    public static string Export(IEnumerable<Role> roles, bool includeMemory, DateTime now)
    {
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
            }).ToArray()),
        };
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
