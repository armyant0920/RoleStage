using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

public sealed record ImportResult(int Added, int Updated, List<string> Skipped)
{
    public List<string> AddedNames { get; init; } = [];
    public List<string> UpdatedNames { get; init; } = [];

    /// <summary>給使用者看的結果，列出名字。</summary>
    public string Summary() =>
        "匯入完成：新增 " + Added + " 個" + (AddedNames.Count > 0 ? "（" + string.Join("、", AddedNames) + "）" : "")
        + "、更新 " + Updated + " 個" + (UpdatedNames.Count > 0 ? "（" + string.Join("、", UpdatedNames) + "；內容有變的，更新前已存一版）" : "")
        + (Skipped.Count > 0 ? "；略過 " + string.Join("、", Skipped) : "") + "。";
}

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
    /// <summary>
    /// 匯入角色包。成品匯出的照 id 對應；其他 AI 照「角色包引導」寫的沒有 id，照名稱或別名對應到角色庫的角色。
    /// 對到的角色更新前存一版；檔案裡沒寫的欄位（或空白的記憶）保留角色庫原本的內容。
    /// </summary>
    public async Task<ImportResult> ImportAsync(string json, bool includeMemory, CancellationToken ct)
    {
        JsonObject? j;
        try { j = JsonNode.Parse(StageExport.CleanJson(json), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject; }
        catch (JsonException e)
        {
            throw new StageException(400, "invalid_json", "不是有效的 JSON" + (e.LineNumber != null ? "（第 " + (e.LineNumber + 1) + " 行、第 " + (e.BytePositionInLine + 1) + " 個位元組附近）" : "") + "，請請 AI 重新輸出完整的 JSON");
        }
        if (j?["format"]?.ToString() != PackFormat || j["roles"] is not JsonArray arr)
            throw new StageException(400, "invalid_pack", "不是角色包（format 應為 multi-role-chat-roles，角色放在 roles 陣列）");
        int added = 0, updated = 0;
        var skipped = new List<string>();
        var addedNames = new List<string>();
        var updatedNames = new List<string>();
        var n = await db.Roles.CountAsync(ct);
        var lib = await db.Roles.ToListAsync(ct);
        var seen = new HashSet<int>();
        static string Low(string t) => t.Trim().ToLowerInvariant();
        foreach (var xn in arr)
        {
            if (xn is not JsonObject x) { skipped.Add("（不是角色物件的項目）"); continue; }
            string S(string k, int max = 8000) => x[k] is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Length > max ? s[..max] : s) : "";
            bool Has(string k) => x[k] is JsonValue v && v.TryGetValue<string>(out _);
            var name = TextUtil.Clip(S("name").Trim(), 40);
            if (name.Length == 0) { skipped.Add("（沒有名字的角色）"); continue; }
            var aliases = x["aliases"] is JsonArray al ? al.Select(a => a is JsonValue v && v.TryGetValue<string>(out var s) ? TextUtil.Clip(s.Trim(), 40) : "").Where(s => s.Length > 0 && s != name).Distinct().Take(20).ToList() : null;
            var key = S("id").Trim();
            var r = key.Length > 0 ? lib.FirstOrDefault(y => y.Key == key) : null;
            if (r == null)
            {
                // 沒有 id（或角色庫沒有這個 id）：照名稱或別名對應，只有唯一一個時才算
                var labels = new[] { name }.Concat(aliases ?? []).Select(Low).ToHashSet();
                var hits = lib.Where(y => new[] { y.Name }.Concat(y.AliasList()).Select(Low).Any(labels.Contains)).ToList();
                if (hits.Count > 1) { skipped.Add(name + "（角色庫有 " + hits.Count + " 個角色同名或別名相同，請改用「匯入對話」逐一選擇）"); continue; }
                r = hits.FirstOrDefault();
            }
            if (r != null && !seen.Add(r.Id)) { skipped.Add(name + "（檔案裡重複）"); continue; }
            var isNew = r == null;
            if (r == null)
            {
                r = new Role { Key = key.Length > 0 ? TextUtil.Clip(key, 64) : NewKey(), Color = Colors[n++ % Colors.Length] };
                added++; addedNames.Add(name);
            }
            string Keep(string k, string old, int max) => isNew || Has(k) ? S(k, max) : old;
            var persona = Keep("persona", r.Persona, 3000);
            var skills = Keep("skills", r.Skills, 3000);
            var style = Keep("style", r.Style, 2000);
            var memory = includeMemory && (isNew || S("memory").Trim().Length > 0) ? S("memory", 4000) : r.Memory;
            if (!isNew)
            {
                updated++; updatedNames.Add(r.Name == name ? name : r.Name + "（檔案裡叫" + name + "）");
                if (VersionChanged(r, persona, skills, style, memory)) await SnapshotAsync(r, "覆蓋前（匯入角色）", ct);
            }
            r.Name = name;
            if (S("color") is { Length: > 0 and <= 16 } c) r.Color = c;
            if (isNew || Has("tier")) r.Tier = Tiers.Contains(S("tier")) ? S("tier") : "default";
            if (isNew || aliases != null) r.Aliases = string.Join("\n", aliases ?? []);
            r.Persona = persona;
            r.Skills = skills;
            r.Style = style;
            r.Memory = memory;
            await SaveAsync(r, ct);
            if (isNew) lib.Add(r);
            seen.Add(r.Id);
        }
        return new ImportResult(added, updated, skipped) { AddedNames = addedNames, UpdatedNames = updatedNames };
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
