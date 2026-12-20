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
            else updated++;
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
