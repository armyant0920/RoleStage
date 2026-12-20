using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

public sealed record ImportResult(int Added, int Updated, List<string> Skipped);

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
    public async Task<ImportResult> ImportAsync(string json, bool includeMemory, CancellationToken ct)
    {
        JsonObject? j;
        try { j = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { throw new StageException(400, "invalid_json", "不是有效的 JSON"); }
        if (j?["format"]?.GetValue<string>() != PackFormat || j["roles"] is not JsonArray arr)
            throw new StageException(400, "invalid_pack", "不是角色包（format 應為 multi-role-chat-roles）");
        int added = 0, updated = 0;
        var skipped = new List<string>();
        var n = await db.Roles.CountAsync(ct);
        foreach (var x in arr.OfType<JsonObject>())
        {
            string S(string k) => x[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            var name = S("name").Trim();
            if (name.Length == 0) { skipped.Add("（沒有名字的角色）"); continue; }
            var key = S("id").Trim();
            var r = key.Length > 0 ? await db.Roles.FirstOrDefaultAsync(y => y.Key == key, ct) : null;
            if (r == null) { r = new Role { Key = key.Length > 0 ? TextUtil.Clip(key, 64) : NewKey(), Color = Colors[n++ % Colors.Length] }; added++; }
            else
            {
                updated++;
                if (VersionChanged(r, S("persona"), S("skills"), S("style"), includeMemory ? S("memory") : r.Memory)) await SnapshotAsync(r, "覆蓋前（匯入角色）", ct);
            }
            r.Name = name;
            if (S("color") is { Length: > 0 and <= 16 } c) r.Color = c;
            r.Tier = S("tier") is { Length: > 0 } t ? t : "default";
            r.Aliases = x["aliases"] is JsonArray al ? string.Join("\n", al.Select(a => a is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0)) : "";
            r.Persona = S("persona");
            r.Skills = S("skills");
            r.Style = S("style");
            if (includeMemory) r.Memory = S("memory");
            await SaveAsync(r, ct);
        }
        return new ImportResult(added, updated, skipped);
    }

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
