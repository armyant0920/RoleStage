using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

/// <summary>匯出對話（Markdown）要包含的私密內容。預設只有公開內容與觀察報告（成品的 xpOpts）。</summary>
public sealed record MarkdownOptions(bool Sys = false, bool Thoughts = false, bool Briefs = false, bool Docs = false, bool Reports = true, bool Retracted = false);

/// <summary>匯入的結果：新建、更新、沿用的角色名稱，建立的場次，以及對不到的角色與略過的項目。</summary>
public sealed record BackupImportResult(int Roles, int Stages, List<int> StageIds, List<string> Missing,
    List<string> Created, List<string> Updated, List<string> Reused, List<string> Skipped)
{
    /// <summary>單向同步：之前從同一台匯入過、這次內容有變而更新的場次數。</summary>
    public int Synced { get; init; }
    /// <summary>單向同步：之前從同一台匯入過、內容沒變而沒動的場次數。</summary>
    public int Unchanged { get; init; }

    /// <summary>給管理頁顯示的一段話。</summary>
    public string Summary()
    {
        var o = new List<string> { Synced + Unchanged > 0
            ? "新匯入 " + (Stages - Synced - Unchanged) + " 場，更新之前匯入過的 " + Synced + " 場，沒有變的 " + Unchanged + " 場"
            : "已匯入 " + Stages + " 場" };
        if (Created.Count > 0) o.Add("新建角色：" + string.Join("、", Created));
        if (Updated.Count > 0) o.Add("更新角色（更新前已存一版）：" + string.Join("、", Updated));
        if (Reused.Count > 0) o.Add("沿用角色庫的：" + string.Join("、", Reused));
        if (Missing.Count > 0) o.Add("角色庫和檔案裡都找不到：" + string.Join("、", Missing) + "，這些角色沒有加進場次");
        if (Skipped.Count > 0) o.Add("略過：" + string.Join("；", Skipped));
        return string.Join("。", o) + "。";
    }
}

/// <summary>
/// 匯出與匯入：
/// <list type="bullet">
/// <item>對話的 Markdown（成品的 roomMd）。</item>
/// <item>完整備份（成品的 exportJSON／doImport，格式 multi-role-chat v1）：和成品互通，可以把成品的聊天室搬進 RoleStage，反之亦然。</item>
/// <item>另存成新場次（成品的「另存成新聊天室」）。</item>
/// </list>
/// </summary>
public sealed class StageExport(RoleStageDb db, RoleLibrary lib, TagService tags, StageService stages, TimeProvider time)
{
    public const string BackupFormat = "multi-role-chat";

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private string Fmt(DateTime utc)
    {
        var d = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), time.LocalTimeZone);
        return d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>成品的 safeName：檔名只留文字、數字、空白與 . _ -。</summary>
    public static string SafeName(string t)
    {
        var sb = new StringBuilder();
        foreach (var r in (t ?? "").EnumerateRunes())
            sb.Append(Rune.IsLetterOrDigit(r) || r.Value is ' ' or '.' or '_' or '-' ? r.ToString() : " ");
        var s = string.Join(" ", sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return s.Length == 0 ? "chat" : s.Length > 60 ? s[..60] : s;
    }

    private async Task<Stage> LoadAsync(int id, CancellationToken ct)
        => await db.Stages.AsNoTracking().Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).Include(x => x.Documents)
            .AsSplitQuery().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw StageService.NotFound();

    // ---------------- Markdown ----------------

    public string MarkdownFileName(Stage s) => SafeName(s.Name) + "-" + Fmt(Now)[..10] + ".md";

    public async Task<(string Name, string Text)> MarkdownAsync(int stageId, MarkdownOptions o, CancellationToken ct)
    {
        var s = await LoadAsync(stageId, ct);
        var msgs = await db.StageMessages.AsNoTracking().Where(m => m.StageId == stageId).OrderBy(m => m.Seq).ToListAsync(ct);
        var thoughts = o.Thoughts ? await db.Thoughts.AsNoTracking().Where(t => t.StageId == stageId).OrderBy(t => t.Id).ToListAsync(ct) : [];
        var selfs = o.Briefs ? await db.SelfChecks.AsNoTracking().Where(t => t.StageId == stageId).OrderBy(t => t.Id).ToListAsync(ct) : [];
        var reports = o.Reports ? await db.StageReports.AsNoTracking().Where(t => t.StageId == stageId).OrderBy(t => t.Id).ToListAsync(ct) : [];
        var roleNames = s.Roles.ToDictionary(r => r.RoleId, r => r.Role.Name);
        var gone = msgs.Where(m => m.RoleId != null && !roleNames.ContainsKey(m.RoleId.Value)).Select(m => m.RoleId!.Value).Distinct().ToList();
        foreach (var r in await db.Roles.AsNoTracking().Where(r => gone.Contains(r.Id)).ToListAsync(ct)) roleNames[r.Id] = r.Name;
        string RoleName(int? id) => id != null && roleNames.TryGetValue(id.Value, out var n) ? n : "已刪除的角色";
        var humans = s.Humans.ToDictionary(h => h.Id);
        var hostLabel = s.Humans.Count(h => h.Present) == 1 ? s.Humans.First(h => h.Present).Name : "主持人";
        string Who(StageMessage m) => m.Kind switch
        {
            MessageKind.Human => m.HumanId != null && humans.TryGetValue(m.HumanId.Value, out var h) ? h.Name : (m.SpeakerName.Length > 0 ? m.SpeakerName : hostLabel),
            MessageKind.Narration => "旁白",
            MessageKind.System => "系統",
            _ => (m.SpeakerName.Length > 0 ? m.SpeakerName : RoleName(m.RoleId)) + (m.Puppet ? "（由主持方代為發言）" : ""),
        };

        var L = new List<string> { "# " + s.Name, "" };
        L.Add("- 狀態：" + (s.Status == StageStatus.Open ? "進行中" : "已散會"));
        if (msgs.Count > 0) L.Add("- 時間：" + Fmt(msgs.Min(m => m.CreatedAt)) + " ～ " + Fmt(msgs.Max(m => m.CreatedAt)));
        if (s.Spectate) L.Add("- 主持方旁觀（不在場），角色之間自己對話");
        else
        {
            var hs = s.Humans.Where(h => h.Present).ToList();
            L.Add("- 真人：" + (hs.Count == 0 ? "主持人" : string.Join("、", hs.Select(h => h.Name + (h.Identity.Length > 0 ? "（" + h.Identity + "）" : "")))));
        }
        L.Add("- 角色：" + (s.Roles.Count > 0 ? string.Join("、", s.Roles.OrderBy(r => r.Position).Select(r => r.Role.Name)) : "（無）"));
        L.Add("- 匯出時間：" + Fmt(Now));
        L.Add("");
        if (s.Topic.Length > 0) { L.Add("## 場景說明"); L.Add(""); L.Add(s.Topic); L.Add(""); }
        if (o.Briefs)
        {
            if (s.Goal.Trim().Length > 0) { L.Add("## 檢查目標"); L.Add(""); L.Add(s.Goal.Trim()); L.Add(""); }
            var bs = s.Roles.Where(r => r.Brief.Trim().Length > 0).OrderBy(r => r.Position).ToList();
            if (bs.Count > 0)
            {
                L.Add("## 私下交代"); L.Add("");
                foreach (var r in bs) { L.Add("### " + r.Role.Name); L.Add(""); L.Add(r.Brief.Trim()); L.Add(""); }
            }
            var scs = selfs.GroupBy(x => x.RoleId).ToList();
            if (scs.Count > 0)
            {
                L.Add("## 角色自評"); L.Add("");
                foreach (var g in scs)
                {
                    L.Add("### " + RoleName(g.Key)); L.Add("");
                    foreach (var x in g) L.Add("- " + Fmt(x.CreatedAt) + "　" + x.Progress + "%：" + x.View + (x.Need.Length > 0 ? "（還缺：" + x.Need + "）" : ""));
                    L.Add("");
                }
            }
        }
        if (o.Docs && s.Documents.Count > 0)
        {
            L.Add("## 資料"); L.Add("");
            foreach (var d in s.Documents.OrderBy(d => d.Position))
            {
                var n = ImageIdList.Parse(d.ImageIds).Length;
                L.Add("### " + (d.Title.Length > 0 ? d.Title : "（無標題）")); L.Add(""); L.Add(d.Text.Trim() + (n > 0 ? "\n\n（附 " + n + " 張圖）" : "")); L.Add("");
            }
        }
        L.Add("## 對話"); L.Add("");
        var items = msgs.Select(m => (T: m.CreatedAt, M: (StageMessage?)m, Th: (Thought?)null))
            .Concat(thoughts.Select(t => (T: t.CreatedAt, M: (StageMessage?)null, Th: (Thought?)t)))
            .OrderBy(x => x.T).ToList();
        var day = "";
        foreach (var (t, m, th) in items)
        {
            var dt = Fmt(t);
            if (dt[..10] != day) { day = dt[..10]; L.Add("**── " + day + " ──**"); L.Add(""); }
            var hm = dt[11..];
            if (th != null) { L.Add("> （" + RoleName(th.RoleId) + " 心裡想）" + th.Text.Replace("\n", "\n> ")); L.Add(""); continue; }
            if (m!.RetractedAt != null) { L.Add("*" + hm + "　" + Who(m) + " 收回了一則訊息*" + (o.Retracted ? "　（原文：" + m.Text + "）" : "")); L.Add(""); continue; }
            if (m.Kind == MessageKind.System) { if (o.Sys) { L.Add("*" + hm + "　" + m.Text.Replace("\n", " ") + "*"); L.Add(""); } continue; }
            if (m.HostOnly && !o.Sys) continue;
            var imgs = ImageIdList.Parse(m.ImageIds).Length;
            L.Add("**" + Who(m) + "**　" + hm); L.Add(""); L.Add(m.Text + (imgs > 0 ? "\n\n（附 " + imgs + " 張圖）" : "")); L.Add("");
        }
        if (reports.Count > 0)
        {
            L.Add("## 觀察報告"); L.Add("");
            foreach (var x in reports)
            {
                L.Add("### " + x.RoleName + "：" + x.SubjectLabel + (x.Focus.Length > 0 ? "（" + x.Focus + "）" : "")); L.Add("");
                L.Add("*" + Fmt(x.CreatedAt) + "*"); L.Add(""); L.Add(x.Text.Trim()); L.Add("");
            }
        }
        var text = System.Text.RegularExpressions.Regex.Replace(string.Join("\n", L), "\n{3,}", "\n\n") + "\n";
        return (MarkdownFileName(s), text);
    }

    // ---------------- 完整備份（和成品互通） ----------------

    private static long Ms(DateTime utc) => (long)(DateTime.SpecifyKind(utc, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalMilliseconds;
    private static DateTime FromMs(JsonNode? n, DateTime fallback)
    {
        var v = TextUtil.Num(n);
        return v > 0 && v < 253402300799000 ? DateTime.UnixEpoch.AddMilliseconds(v) : fallback;
    }

    /// <summary>這一台（這個資料庫）的識別碼；第一次用到時產生。</summary>
    public async Task<string> InstanceIdAsync(CancellationToken ct)
    {
        var v = await db.AppSettings.AsNoTracking().Where(x => x.Key == AppSetting.InstanceId).Select(x => x.Value).FirstOrDefaultAsync(ct);
        if (!string.IsNullOrEmpty(v)) return v;
        var row = new AppSetting { Key = AppSetting.InstanceId, Value = Guid.NewGuid().ToString("N") };
        db.AppSettings.Add(row);
        try { await db.SaveChangesAsync(ct); return row.Value; }
        catch (DbUpdateException)
        {
            // 同時有另一個請求先建好了
            db.Entry(row).State = EntityState.Detached;
            return await db.AppSettings.AsNoTracking().Where(x => x.Key == AppSetting.InstanceId).Select(x => x.Value).FirstAsync(ct);
        }
    }

    /// <summary>
    /// 完整備份：角色庫的所有角色與指定的場次。成品看得懂的欄位照成品；
    /// 多位真人等 RoleStage 才有的資料放在 rsHumans、rsHuman 欄位，成品匯入時會忽略。
    /// </summary>
    public async Task<string> BackupAsync(IReadOnlyCollection<int> stageIds, CancellationToken ct)
    {
        var source = await InstanceIdAsync(ct);
        var roles = await db.Roles.AsNoTracking().Include(r => r.Tags).OrderBy(r => r.Id).ToListAsync(ct);
        var tagNames = await db.Tags.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var versions = (await db.RoleVersions.AsNoTracking().OrderBy(v => v.Id).ToListAsync(ct)).GroupBy(v => v.RoleId).ToDictionary(g => g.Key, g => g.ToList());
        var habits = (await db.RolePlatformHabits.AsNoTracking().ToListAsync(ct)).GroupBy(h => h.RoleId).ToDictionary(g => g.Key, g => g.OrderBy(h => h.Platform).ToList());
        var keyOf = roles.ToDictionary(r => r.Id, r => r.Key);
        string Key(int? id) => id != null && keyOf.TryGetValue(id.Value, out var k) ? k : "deleted-" + id;
        var jRoles = new JsonArray(roles.Select(r => (JsonNode)new JsonObject
        {
            ["id"] = r.Key, ["name"] = r.Name, ["color"] = r.Color, ["tier"] = r.Tier,
            ["aliases"] = new JsonArray(r.AliasList().Select(a => (JsonNode)a).ToArray()),
            ["persona"] = r.Persona, ["skills"] = r.Skills, ["memory"] = r.Memory, ["style"] = r.Style,
            // RoleStage 加的欄位：成品不認得會略過
            ["tags"] = new JsonArray(r.Tags.Select(t => tagNames.GetValueOrDefault(t.TagId, "")).Where(n => n.Length > 0).Order().Select(n => (JsonNode)n).ToArray()),
            // RoleStage 加的：各平台習慣（平台代號 → 文字）；成品匯入時會忽略
            ["rsPlatformHabits"] = new JsonObject(habits.GetValueOrDefault(r.Id, []).Select(h => KeyValuePair.Create(h.Platform, (JsonNode?)h.Text))),
            ["history"] = new JsonArray((versions.GetValueOrDefault(r.Id) ?? []).Select(v => (JsonNode)new JsonObject
            {
                ["t"] = Ms(v.CreatedAt), ["reason"] = v.Reason, ["persona"] = v.Persona, ["skills"] = v.Skills, ["style"] = v.Style, ["memory"] = v.Memory,
            }).ToArray()),
        }).ToArray());

        var jRooms = new JsonArray();
        var jImages = new JsonObject();
        foreach (var id in stageIds.Distinct())
        {
            var s = await LoadAsync(id, ct);
            var msgs = await db.StageMessages.AsNoTracking().Where(m => m.StageId == id).OrderBy(m => m.Seq).ToListAsync(ct);
            var thoughts = await db.Thoughts.AsNoTracking().Where(t => t.StageId == id).OrderBy(t => t.Id).ToListAsync(ct);
            var selfs = await db.SelfChecks.AsNoTracking().Where(t => t.StageId == id).OrderBy(t => t.Id).ToListAsync(ct);
            var reports = await db.StageReports.AsNoTracking().Where(t => t.StageId == id).OrderBy(t => t.Id).ToListAsync(ct);
            var used = msgs.SelectMany(m => ImageIdList.Parse(m.ImageIds)).Concat(s.Documents.SelectMany(d => ImageIdList.Parse(d.ImageIds))).ToHashSet();
            foreach (var img in await db.StageImages.AsNoTracking().Where(i => i.StageId == id).ToListAsync(ct))
                if (used.Contains(img.Id)) jImages["i" + img.Id] = ImageStore.ToDataUrl(img);
            static JsonArray Imgs(string? ids) => new(ImageIdList.Parse(ids).Select(x => (JsonNode)("i" + x)).ToArray());
            var hs = s.Humans.OrderBy(h => h.Id).ToList();
            // 成品只有兩位真人：使用者（user）與出題者（owner）。第一位是 user，第二位是 owner，其他的也寫成 user 並帶上名字
            string WhoHuman(int? hid) => hs.Count > 1 && hs[1].Id == hid ? "owner" : "user";
            var host = hs.FirstOrDefault();
            var owner = hs.Skip(1).FirstOrDefault();
            string SubjectOut(string sub) => sub.StartsWith("role:", StringComparison.Ordinal) && int.TryParse(sub[5..], out var rid) ? Key(rid)
                : sub.StartsWith("human:", StringComparison.Ordinal) ? "host" : sub;
            jRooms.Add(new JsonObject
            {
                ["id"] = "rs" + s.Id, ["name"] = s.Name, ["topic"] = s.Topic,
                ["roleIds"] = new JsonArray(s.Roles.OrderBy(r => r.Position).Select(r => (JsonNode)Key(r.RoleId)).ToArray()),
                ["muted"] = new JsonArray(s.Roles.Where(r => r.Muted).Select(r => (JsonNode)Key(r.RoleId)).ToArray()),
                ["status"] = s.Status == StageStatus.Open ? "open" : "ended", ["maxTurns"] = s.MaxTurns, ["created"] = Ms(s.CreatedAt),
                ["quietSec"] = s.QuietSeconds, ["hostName"] = host?.Name ?? "", ["hostAs"] = host?.Identity ?? "",
                ["ownerName"] = owner?.Name ?? "", ["ownerAs"] = owner?.Identity ?? "",
                ["limitMin"] = s.LimitMinutes, ["startedAt"] = s.StartedAt is { } st ? Ms(st) : null, ["goal"] = s.Goal, ["goalAuto"] = s.GoalAuto,
                ["thoughtsOn"] = s.ThoughtsOn, ["thinkLite"] = s.ThinkLite, ["spectate"] = s.Spectate, ["archived"] = s.Archived,
                ["docs"] = new JsonArray(s.Documents.OrderBy(d => d.Position).Select(d => (JsonNode)new JsonObject
                {
                    ["id"] = "d" + d.Id, ["title"] = d.Title, ["text"] = d.Text, ["imgs"] = Imgs(d.ImageIds), ["all"] = d.VisibleToAll,
                    ["vis"] = new JsonArray(d.VisibleRoleIdList().Select(v => (JsonNode)Key(v)).ToArray()),
                }).ToArray()),
                ["briefs"] = new JsonObject(s.Roles.Where(r => r.Brief.Trim().Length > 0).Select(r => KeyValuePair.Create(Key(r.RoleId), (JsonNode?)r.Brief))),
                ["messages"] = new JsonArray(msgs.Select(m =>
                {
                    var o = new JsonObject
                    {
                        ["id"] = "m" + m.Id, ["t"] = Ms(m.CreatedAt),
                        ["who"] = m.Kind switch { MessageKind.Human => WhoHuman(m.HumanId), MessageKind.Role => Key(m.RoleId), _ => "sys" },
                        ["name"] = m.SpeakerName, ["text"] = m.Text, ["imgs"] = Imgs(m.ImageIds), ["hostOnly"] = m.HostOnly,
                    };
                    if (m.Kind == MessageKind.Narration) o["narr"] = true;
                    if (m.Puppet) o["puppet"] = true;
                    if (m.Kind == MessageKind.Human && hs.FirstOrDefault(h => h.Id == m.HumanId) is { } hh) o["rsHuman"] = hh.ExternalId;
                    if (m.RetractedAt != null)
                        o["retracted"] = new JsonObject
                        {
                            ["t"] = Ms(m.RetractedAt.Value), ["by"] = "",
                            ["seen"] = new JsonArray((m.RetractSeenBy ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => (JsonNode)Key(int.Parse(x, CultureInfo.InvariantCulture))).ToArray()),
                        };
                    return (JsonNode)o;
                }).ToArray()),
                ["thoughts"] = new JsonArray(thoughts.Select(t => (JsonNode)new JsonObject
                {
                    ["id"] = "t" + t.Id, ["t"] = Ms(t.CreatedAt), ["roleId"] = Key(t.RoleId), ["name"] = keyOf.ContainsKey(t.RoleId) ? roles.First(r => r.Id == t.RoleId).Name : "",
                    ["text"] = t.Text, ["after"] = t.AfterMessageId is { } a ? "m" + a : "",
                }).ToArray()),
                ["selfChecks"] = new JsonObject(selfs.GroupBy(x => x.RoleId).Select(g => KeyValuePair.Create(Key(g.Key), (JsonNode?)new JsonArray(g.Select(x => (JsonNode)new JsonObject
                {
                    ["t"] = Ms(x.CreatedAt), ["p"] = x.Progress, ["view"] = x.View, ["need"] = x.Need,
                }).ToArray())))),
                ["reports"] = new JsonArray(reports.Select(x => (JsonNode)new JsonObject
                {
                    ["id"] = "p" + x.Id, ["t"] = Ms(x.CreatedAt), ["roleId"] = Key(x.RoleId), ["name"] = x.RoleName, ["subject"] = SubjectOut(x.Subject),
                    ["subj"] = x.SubjectLabel, ["focus"] = x.Focus, ["text"] = x.Text,
                }).ToArray()),
                ["rsHumans"] = new JsonArray(hs.Select(h => (JsonNode)new JsonObject { ["externalId"] = h.ExternalId, ["name"] = h.Name, ["identity"] = h.Identity, ["present"] = h.Present }).ToArray()),
            });
        }
        var root = new JsonObject
        {
            ["format"] = BackupFormat, ["version"] = 1, ["exported"] = Fmt(Now), ["roles"] = jRoles, ["rooms"] = jRooms, ["images"] = jImages,
            // RoleStage 加的：這一台的識別碼，另一台再次匯入時用來對回之前匯入的場次（單向同步）；成品匯入時會忽略
            ["rsSource"] = source,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>
    /// 匯入完整備份（成品或 RoleStage 匯出的）。角色以 id 對應角色庫（覆蓋前存一版）；聊天室一律建成新的場次。
    /// 聊天室裡的角色可以用名稱或別名指定（不分大小寫），對不到的列在 Missing。
    /// </summary>
    /// <summary>
    /// 去掉其他 AI 常加的 ```json 圍欄與前後說明文字，取出第一個 { 到最後一個 } 之間的內容。
    /// </summary>
    public static string CleanJson(string text)
    {
        var t = text ?? "";
        var fence = System.Text.RegularExpressions.Regex.Match(t, "```(?:json)?\\s*\\n(.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (fence.Success) t = fence.Groups[1].Value;
        var a = t.IndexOf('{');
        var b = t.LastIndexOf('}');
        return a >= 0 && b > a ? t[a..(b + 1)] : t;
    }

    /// <summary>解析完整備份或場景檔（容忍 AI 輸出的說明文字、圍欄、多餘逗號與註解）。</summary>
    public static JsonObject ParseBackup(string json)
    {
        JsonObject? j;
        try { j = JsonNode.Parse(CleanJson(json), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject; }
        catch (JsonException e)
        {
            throw new StageException(400, "invalid_json", "不是有效的 JSON" + (e.LineNumber != null ? "（第 " + (e.LineNumber + 1) + " 行、第 " + (e.BytePositionInLine + 1) + " 個位元組附近）" : "") + "，請請 AI 重新輸出完整的 JSON");
        }
        if (j == null || (j["format"] is JsonNode fm && fm.ToString() != BackupFormat) || (j["format"] == null && j["rooms"] is not JsonArray))
            throw new StageException(400, "invalid_backup", "檔案格式不符：需要「多角色模擬」或 RoleStage 匯出的完整備份，或照匯入引導寫的場景檔（format 為 multi-role-chat）");
        return j;
    }

    private static string Low(string t) => t.Trim().ToLowerInvariant();
    private static IEnumerable<string> FileLabels(JsonObject x)
        => new[] { x["name"] }.Concat(x["aliases"] as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? Low(s) : "").Where(s => s.Length > 0);
    private static bool SameRole(JsonObject x, Role r)
    {
        var mine = new[] { r.Name }.Concat(r.AliasList()).Select(Low).ToHashSet();
        return FileLabels(x).Any(mine.Contains);
    }

    /// <summary>
    /// 檔案裡有沒有 id 對不到、但名稱或別名和角色庫相符的角色：有的話要先讓使用者逐一決定
    /// 整合、覆蓋、沿用或另外新建（成品的 openPkg），回傳檔案裡全部的角色；沒有就回傳 null，直接匯入。
    /// </summary>
    public async Task<List<JsonObject>?> RolesToReviewAsync(JsonObject j, CancellationToken ct)
    {
        var roles = (j["roles"] as JsonArray ?? []).OfType<JsonObject>().Where(x => x["name"] is JsonValue v && v.TryGetValue<string>(out var n) && n.Trim().Length > 0).ToList();
        if (roles.Count == 0) return null;
        var lib0 = await db.Roles.AsNoTracking().ToListAsync(ct);
        var keys = lib0.Select(r => r.Key).ToHashSet();
        var hit = roles.Any(x => !(x["id"] is JsonValue v && v.TryGetValue<string>(out var id) && keys.Contains(id.Trim())) && lib0.Any(r => SameRole(x, r)));
        return hit ? roles : null;
    }

    /// <summary>
    /// 匯入完整備份或其他 AI 照「匯入引導」寫的場景檔。
    /// roleMap：使用者在逐一選擇的畫面已經處理好的角色（檔案裡的名稱或 id，小寫 → 角色編號），這些角色不再建立或更新，
    /// 場次裡引用它們的地方都指向對應的角色。沒有 roleMap 時，id 對不到、名稱只對到一個角色庫角色的，沿用角色庫的設定。
    /// </summary>
    public async Task<BackupImportResult> ImportBackupAsync(string json, CancellationToken ct, IReadOnlyDictionary<string, int>? roleMap = null)
    {
        var j = ParseBackup(json);
        var jRoles = j["roles"] as JsonArray ?? [];
        static string S(JsonNode? n, int max = 8000) => n is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Length > max ? s[..max] : s) : "";
        static List<string> Ids(JsonNode? n) => n is JsonArray a ? a.Select(x => S(x)).Where(x => x.Length > 0).ToList() : [];
        static bool B(JsonNode? n, bool dflt) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : dflt;

        // 角色：有 id 的照 id 對應（完整備份）；沒有 id 的照名稱或別名對應（其他 AI 寫的），對到就沿用角色庫的設定
        var nRoles = 0;
        var createdRoles = new List<string>();
        var updated = new List<string>();
        var reused = new List<string>();
        var skipped = new List<string>();
        var count = await db.Roles.CountAsync(ct);
        var lib0 = await db.Roles.AsNoTracking().ToListAsync(ct);
        int? Mapped(string k) => roleMap != null && k.Trim().Length > 0 && roleMap.TryGetValue(Low(k), out var id) ? id : null;
        foreach (var xn in jRoles)
        {
            if (xn is not JsonObject x || S(x["name"]).Trim().Length == 0) { skipped.Add("roles 裡有一個角色沒有名字"); continue; }
            var name = S(x["name"]).Trim();
            var key = S(x["id"]).Trim();
            if (Mapped(name) != null || Mapped(key) != null) { nRoles++; continue; }
            var r = key.Length > 0 ? await db.Roles.FirstOrDefaultAsync(y => y.Key == key, ct) : null;
            if (r == null)
            {
                var same = lib0.Where(y => SameRole(x, y)).ToList();
                if (same.Count == 1) { reused.Add(same[0].Name); continue; }
            }
            var isNew = r == null;
            if (r == null) r = new Role { Key = key.Length > 0 ? TextUtil.Clip(key, 64) : RoleLibrary.NewKey(), Color = RoleLibrary.Colors[count++ % RoleLibrary.Colors.Length] };
            else if (RoleLibrary.VersionChanged(r, S(x["persona"]), S(x["skills"]), S(x["style"]), S(x["memory"]))) await lib.SnapshotAsync(r, "覆蓋前（匯入備份）", ct);
            r.Name = name;
            if (S(x["color"]) is { Length: > 0 and <= 16 } c) r.Color = c;
            r.Tier = RoleLibrary.Tiers.Contains(S(x["tier"])) ? S(x["tier"]) : "default";
            r.Aliases = string.Join("\n", Ids(x["aliases"]).Take(20));
            (r.Persona, r.Skills, r.Style, r.Memory) = (S(x["persona"]), S(x["skills"]), S(x["style"]), S(x["memory"]));
            await lib.SaveAsync(r, ct);
            // 標籤（RoleStage 加的欄位）：沒有的標籤就建立；更新既有角色時只加不減
            var tagIds = await tags.EnsureByNamesAsync(Ids(x["tags"]), skipped, ct);
            if (tagIds.Count > 0) await tags.AddToRoleAsync(r.Id, tagIds, ct);
            // 各平台習慣（RoleStage 加的欄位）：檔案裡有的平台以檔案為準
            if (x["rsPlatformHabits"] is JsonObject hb && hb.Count > 0)
            {
                var have = await db.RolePlatformHabits.Where(h => h.RoleId == r.Id).ToListAsync(ct);
                foreach (var (plat, val) in hb)
                {
                    var pkey = TextUtil.Clip(plat.Trim().ToLowerInvariant(), 16);
                    var text = TextUtil.Clip(S(val).Trim(), RolePlatformHabit.MaxLength);
                    if (pkey.Length == 0) continue;
                    var row = have.FirstOrDefault(h => h.Platform == pkey);
                    if (text.Length == 0) { if (row != null) db.RolePlatformHabits.Remove(row); continue; }
                    if (row == null) db.RolePlatformHabits.Add(row = new RolePlatformHabit { RoleId = r.Id, Platform = pkey });
                    row.Text = text;
                    row.UpdatedAt = Now;
                }
                await db.SaveChangesAsync(ct);
            }
            (isNew ? createdRoles : updated).Add(r.Name);
            if (isNew && x["history"] is JsonArray hist)
            {
                foreach (var h in hist.OfType<JsonObject>().TakeLast(MeetingService.MaxVersions))
                    db.RoleVersions.Add(new RoleVersion
                    {
                        RoleId = r.Id, Reason = TextUtil.Clip(S(h["reason"]), 120), Persona = S(h["persona"]), Skills = S(h["skills"]), Style = S(h["style"]), Memory = S(h["memory"]),
                        CreatedAt = FromMs(h["t"], Now),
                    });
                await db.SaveChangesAsync(ct);
            }
            nRoles++;
        }

        var all = await db.Roles.AsNoTracking().ToListAsync(ct);
        var missing = new HashSet<string>();
        int? ByName(string k)
        {
            var n = k.Trim().ToLowerInvariant();
            var hit = all.Where(y => new[] { y.Name }.Concat(y.AliasList()).Any(a => a.Trim().ToLowerInvariant() == n)).ToList();
            return hit.Count == 1 ? hit[0].Id : null;
        }
        // 聊天室的參與者：id 或名稱都可以；對不到的回報
        int? RoleRef(string k)
        {
            if (Mapped(k) is { } mid) return mid;
            var r = all.FirstOrDefault(y => y.Key == k);
            if (r != null) return r.Id;
            var id = ByName(k);
            if (id == null) missing.Add(k);
            return id;
        }
        // 歷史紀錄裡的發言者：對不到的保留原樣（舊備份可能有已刪除的角色），不回報
        int? Speaker(string k) => Mapped(k) ?? all.FirstOrDefault(y => y.Key == k)?.Id ?? ByName(k);

        var imageData = j["images"] as JsonObject ?? [];
        var stageIds = new List<int>();
        // 單向同步：檔案來自另一台 RoleStage 時，記住每一場的來源；再次匯入同一場時更新之前匯入的那一場，內容沒變就不動
        var source = S(j["rsSource"], 64).Trim();
        if (source == await InstanceIdAsync(ct)) source = "";
        int synced = 0, unchanged = 0;
        foreach (var x in (j["rooms"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var roomId = S(x["id"], 50).Trim();
            var importRef = source.Length > 0 && roomId.Length > 0 ? source + ":" + roomId : null;
            var importHash = importRef == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(x.ToJsonString()))).ToLowerInvariant();
            var keepTags = "";
            if (importRef != null && await db.Stages.FirstOrDefaultAsync(y => y.ImportRef == importRef, ct) is { } prev)
            {
                if (prev.ImportHash == importHash) { stageIds.Add(prev.Id); unchanged++; continue; }
                // 內容變了：以來源為準換掉之前匯入的那一場（這一台加的標籤保留）
                keepTags = prev.Tags;
                await stages.DeleteAsync(prev, ct);
                synced++;
            }
            var created = FromMs(x["created"], Now);
            var s = new Stage
            {
                Name = TextUtil.Clip(S(x["name"]).Trim() is { Length: > 0 } nm ? nm : "匯入的聊天室", 100), Topic = S(x["topic"], 20000),
                // 沒寫狀態的（其他 AI 寫的場景）當作進行中，匯入後就能接著聊
                Status = x["status"] == null || S(x["status"]) == "open" ? StageStatus.Open : StageStatus.Ended,
                MaxTurns = Math.Clamp((int)TextUtil.Num(x["maxTurns"]) is var mt && mt > 0 ? mt : 8, 1, 40),
                QuietSeconds = x["quietSec"] is JsonValue ? Math.Clamp((int)TextUtil.Num(x["quietSec"]), 0, 60) : 4,
                LimitMinutes = Math.Clamp(TextUtil.JsRound(TextUtil.Num(x["limitMin"])), 0, 240),
                StartedAt = x["startedAt"] is JsonValue ? FromMs(x["startedAt"], Now) : null,
                Goal = TextUtil.Clip(S(x["goal"]), 2000), GoalAuto = B(x["goalAuto"], false), ThoughtsOn = B(x["thoughtsOn"], true),
                ThinkLite = B(x["thinkLite"], false), Spectate = B(x["spectate"], false), Archived = B(x["archived"], false),
                CreatedAt = created, UpdatedAt = Now, ImportRef = importRef, ImportHash = importHash, Tags = keepTags,
            };
            if (TextUtil.Num(x["startedAt"]) <= 0) s.StartedAt = null;
            db.Stages.Add(s);
            await db.SaveChangesAsync(ct);
            stageIds.Add(s.Id);

            // 附圖：備份裡的 images 是「編號 → data URL」，每場各存一份
            var imgMap = new Dictionary<string, long>();
            async Task<string> ImportImgs(JsonNode? list, int max)
            {
                var outIds = new List<long>();
                foreach (var k in Ids(list).Take(max))
                {
                    if (!imgMap.TryGetValue(k, out var nid))
                    {
                        if (ImageStore.ParseDataUrl(S(imageData[k], 4_500_000)) is not { } p) continue;
                        var row = new StageImage { StageId = s.Id, MediaType = p.MediaType, Data = p.Data, CreatedAt = Now };
                        db.StageImages.Add(row);
                        await db.SaveChangesAsync(ct);
                        imgMap[k] = nid = row.Id;
                    }
                    outIds.Add(nid);
                }
                return ImageIdList.Join(outIds);
            }
            var roleIds = Ids(x["roleIds"]).Select(RoleRef).OfType<int>().Distinct().ToList();
            var muted = Ids(x["muted"]).Select(RoleRef).OfType<int>().ToHashSet();
            var briefs = (x["briefs"] as JsonObject ?? []).Select(kv => (Id: RoleRef(kv.Key), Text: S(kv.Value, 3000))).Where(b => b.Id != null).ToDictionary(b => b.Id!.Value, b => b.Text);
            var pos = 0;
            foreach (var rid in roleIds)
                s.Roles.Add(new StageRole { StageId = s.Id, RoleId = rid, Muted = muted.Contains(rid), Brief = briefs.GetValueOrDefault(rid, ""), Position = pos++, JoinedAt = created });
            var dpos = 0;
            foreach (var d in (x["docs"] as JsonArray ?? []).OfType<JsonObject>().Take(12))
                s.Documents.Add(new StageDocument
                {
                    StageId = s.Id, Title = TextUtil.Clip(S(d["title"]), 60), Text = S(d["text"], 20000), VisibleToAll = B(d["all"], true),
                    VisibleRoleIds = string.Join(",", Ids(d["vis"]).Select(RoleRef).OfType<int>().Where(roleIds.Contains).Distinct()), Position = dpos++,
                    ImageIds = await ImportImgs(d["imgs"], 4),
                });

            // 真人：RoleStage 匯出的有 rsHumans；成品的是 hostName（使用者）與 ownerName（出題者）
            var humans = new Dictionary<string, StageHuman>();
            if (x["rsHumans"] is JsonArray rh && rh.Count > 0)
            {
                foreach (var h in rh.OfType<JsonObject>())
                {
                    var ext = TextUtil.Clip(S(h["externalId"]).Trim(), 100);
                    if (ext.Length == 0 || humans.ContainsKey(ext)) continue;
                    humans[ext] = new StageHuman { StageId = s.Id, ExternalId = ext, Name = TextUtil.Clip(S(h["name"]), 64) is { Length: > 0 } hn ? hn : "使用者", Identity = TextUtil.Clip(S(h["identity"]), 300), Present = B(h["present"], true), CreatedAt = created };
                }
            }
            var allMsgs = (x["messages"] as JsonArray ?? []).ToList();
            var jMsgs = allMsgs.OfType<JsonObject>().Where(m => m["text"] is JsonValue && m["who"] is JsonValue).TakeLast(20000).ToList();
            if (allMsgs.Count > jMsgs.Count) skipped.Add("「" + s.Name + "」有 " + (allMsgs.Count - jMsgs.Count) + " 則訊息缺少 who 或 text");
            StageHuman HumanFor(JsonObject m)
            {
                var ext = S(m["rsHuman"]);
                if (ext.Length > 0 && humans.TryGetValue(ext, out var h0)) return h0;
                var owner = S(m["who"]) == "owner";
                var key = owner ? "owner" : "host";
                if (!humans.TryGetValue(key, out var h))
                {
                    var name = owner ? S(x["ownerName"]) is { Length: > 0 } on ? on : "出題者" : S(x["hostName"]) is { Length: > 0 } hn2 ? hn2 : "主持人";
                    h = new StageHuman { StageId = s.Id, ExternalId = key, Name = TextUtil.Clip(name, 64), Identity = TextUtil.Clip(S(owner ? x["ownerAs"] : x["hostAs"]), 300), CreatedAt = created };
                    humans[key] = h;
                }
                return h;
            }
            if (humans.Count == 0 && !s.Spectate && S(x["hostName"]).Length > 0)
                humans["host"] = new StageHuman { StageId = s.Id, ExternalId = "host", Name = TextUtil.Clip(S(x["hostName"]), 64), Identity = TextUtil.Clip(S(x["hostAs"]), 300), CreatedAt = created };
            foreach (var m in jMsgs.Where(m => S(m["who"]) is "user" or "owner")) HumanFor(m);
            foreach (var h in humans.Values) s.Humans.Add(h);
            await db.SaveChangesAsync(ct);

            var msgIds = new Dictionary<string, long>();
            var seq = 0;
            var ordered = jMsgs.Select((m, i) => (M: m, I: i, T: FromMs(m["t"], created))).OrderBy(z => z.T).ThenBy(z => z.I).ToList();
            var rows = new List<(string Key, StageMessage Row)>();
            foreach (var (m, _, t) in ordered)
            {
                var who = S(m["who"]);
                var row = new StageMessage { StageId = s.Id, Seq = ++seq, Text = TextUtil.Clip(S(m["text"], 4000), 4000), CreatedAt = t, HostOnly = B(m["hostOnly"], false) };
                if (m["imgs"] is JsonArray { Count: > 0 } mi) row.ImageIds = await ImportImgs(mi, 8) is { Length: > 0 } ii ? ii : null;
                if (who is "user" or "owner") { var h = HumanFor(m); row.Kind = MessageKind.Human; row.HumanId = h.Id; row.SpeakerName = h.Name; }
                else if (who == "sys") { row.Kind = B(m["narr"], false) ? MessageKind.Narration : MessageKind.System; row.SpeakerName = row.Kind == MessageKind.Narration ? "旁白" : "系統"; if (row.Kind == MessageKind.System) row.HostOnly = true; }
                else
                {
                    row.Kind = MessageKind.Role;
                    row.RoleId = Speaker(who);
                    row.SpeakerName = TextUtil.Clip(S(m["name"]) is { Length: > 0 } sn ? sn : all.FirstOrDefault(r => r.Id == row.RoleId)?.Name ?? who, 64);
                    row.Puppet = B(m["puppet"], false);
                }
                if (m["retracted"] is JsonObject rt)
                {
                    row.RetractedAt = FromMs(rt["t"], t);
                    row.RetractSeenBy = string.Join(",", Ids(rt["seen"]).Select(Speaker).OfType<int>().Distinct());
                }
                db.StageMessages.Add(row);
                rows.Add((S(m["id"]), row));
            }
            await db.SaveChangesAsync(ct);
            foreach (var (k, row) in rows) if (k.Length > 0) msgIds[k] = row.Id;
            foreach (var t in (x["thoughts"] as JsonArray ?? []).OfType<JsonObject>().TakeLast(20000))
            {
                if (Speaker(S(t["roleId"])) is not { } rid || S(t["text"]).Length == 0) continue;
                db.Thoughts.Add(new Thought
                {
                    StageId = s.Id, RoleId = rid, Text = TextUtil.Clip(S(t["text"]), 400), CreatedAt = FromMs(t["t"], created),
                    AfterMessageId = msgIds.TryGetValue(S(t["after"]), out var am) ? am : null,
                });
            }
            foreach (var kv in x["selfChecks"] as JsonObject ?? [])
            {
                if (Speaker(kv.Key) is not { } rid || kv.Value is not JsonArray arr) continue;
                foreach (var y in arr.OfType<JsonObject>().TakeLast(20))
                    db.SelfChecks.Add(new SelfCheck
                    {
                        StageId = s.Id, RoleId = rid, Progress = Math.Clamp(TextUtil.JsRound(TextUtil.Num(y["p"])), 0, 100), View = TextUtil.Clip(S(y["view"]), 300),
                        Need = TextUtil.Clip(S(y["need"]), 200), CreatedAt = FromMs(y["t"], created),
                    });
            }
            foreach (var y in (x["reports"] as JsonArray ?? []).OfType<JsonObject>().TakeLast(MeetingService.MaxReports))
            {
                if (S(y["text"]).Length == 0) continue;
                var rid = Speaker(S(y["roleId"])) ?? 0;
                var subj = S(y["subject"]);
                db.StageReports.Add(new StageReport
                {
                    StageId = s.Id, RoleId = rid, RoleName = TextUtil.Clip(S(y["name"]), 64), Subject = subj is "all" or "host" ? subj : Speaker(subj) is { } sr ? "role:" + sr : "all",
                    SubjectLabel = TextUtil.Clip(S(y["subj"]), 120), Focus = TextUtil.Clip(S(y["focus"]), 1000), Text = TextUtil.Clip(S(y["text"]), 6000), CreatedAt = FromMs(y["t"], created),
                });
            }
            await db.SaveChangesAsync(ct);
        }
        return new BackupImportResult(nRoles, stageIds.Count, stageIds, missing.ToList(), createdRoles, updated, reused, skipped) { Synced = synced, Unchanged = unchanged };
    }

    // ---------------- 另存成新場次 ----------------

    /// <summary>用這一場的設定（角色、交代、資料、真人、目標、限時等）開一場新的，不帶對話。</summary>
    public async Task<Stage> CloneAsync(int stageId, string? name, CancellationToken ct)
    {
        var src = await LoadAsync(stageId, ct);
        var n = (name ?? "").Trim();
        var s = new Stage
        {
            ClientId = null, Name = TextUtil.Clip(n.Length > 0 && n != src.Name ? n : src.Name + "（副本）", 100), Topic = src.Topic,
            MaxTurns = src.MaxTurns, QuietSeconds = src.QuietSeconds, ThoughtsOn = src.ThoughtsOn, ThinkLite = src.ThinkLite, Spectate = src.Spectate,
            Goal = src.Goal, GoalAuto = src.GoalAuto, LimitMinutes = src.LimitMinutes, AiProviderId = src.AiProviderId, CreatedAt = Now, UpdatedAt = Now,
        };
        foreach (var r in src.Roles.OrderBy(r => r.Position)) s.Roles.Add(new StageRole { RoleId = r.RoleId, Brief = r.Brief, Muted = r.Muted, Position = r.Position, JoinedAt = Now });
        foreach (var h in src.Humans) s.Humans.Add(new StageHuman { ExternalId = h.ExternalId, Name = h.Name, Identity = h.Identity, Present = h.Present, CreatedAt = Now });
        foreach (var d in src.Documents) s.Documents.Add(new StageDocument { Title = d.Title, Text = d.Text, VisibleToAll = d.VisibleToAll, VisibleRoleIds = d.VisibleRoleIds, Position = d.Position, ImageIds = d.ImageIds });
        db.Stages.Add(s);
        await db.SaveChangesAsync(ct);
        // 資料的附圖各自複製一份，兩場互不影響
        foreach (var d in s.Documents.Where(d => d.ImageIds.Length > 0))
        {
            var outIds = new List<long>();
            foreach (var img in await db.StageImages.AsNoTracking().Where(i => ImageIdList.Parse(d.ImageIds).Contains(i.Id)).ToListAsync(ct))
            {
                var copy = new StageImage { StageId = s.Id, MediaType = img.MediaType, Data = img.Data, CreatedAt = Now };
                db.StageImages.Add(copy);
                await db.SaveChangesAsync(ct);
                outIds.Add(copy.Id);
            }
            d.ImageIds = ImageIdList.Join(outIds);
        }
        await db.SaveChangesAsync(ct);
        return s;
    }
}
