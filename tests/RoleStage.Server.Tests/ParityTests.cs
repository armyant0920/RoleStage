using System.Text.Json;
using System.Text.Json.Nodes;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Tests;

/// <summary>
/// 移植的提示組裝必須和成品一字不差（只有一位真人的情況）。
/// 對照資料由 tests/parity/make-fixtures.js 以成品自己的函式產生。
/// </summary>
public class ParityTests
{
    private static readonly JsonObject Fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "parity.json")))!.AsObject();

    public static IEnumerable<object[]> Cases()
    {
        foreach (var sc in Fixture["scenarios"]!.AsArray())
            foreach (var kv in sc!["expected"]!.AsObject())
                yield return [sc["key"]!.GetValue<string>(), kv.Key];
    }

    private static DateTime Ms(JsonNode? n) => DateTime.UnixEpoch.AddMilliseconds(n!.GetValue<double>());

    internal static StageSnapshot ToSnapshot(JsonNode sc)
    {
        string S(JsonNode? n) => n?.GetValue<string>() ?? "";
        var roles = sc["roles"]!.AsArray().Select(r => new SRole(r!["id"]!.GetValue<int>(), S(r["name"]),
            (r["aliases"] as JsonArray)?.Select(a => a!.GetValue<string>()).ToArray() ?? [], "#000", "default",
            S(r["persona"]), S(r["skills"]), S(r["memory"]), S(r["style"]), S(r["brief"]), r["muted"]?.GetValue<bool>() == true,
            (r["whispers"] as JsonArray)?.Select(w => w!.GetValue<string>()).ToArray())).ToList();
        var humans = sc["human"] is JsonObject h ? new List<SHuman> { new(100, "h", S(h["name"]), S(h["identity"]), true) } : [];
        long id = 0;
        var msgs = sc["messages"]!.AsArray().Select(m =>
        {
            var kind = S(m!["kind"]) switch { "human" => MessageKind.Human, "role" => MessageKind.Role, "narr" => MessageKind.Narration, _ => MessageKind.System };
            int? rid = kind == MessageKind.Role ? m["roleId"]!.GetValue<int>() : null;
            id++;
            return new SMsg(id, (int)id, kind, kind == MessageKind.Human ? 100 : null, rid,
                kind == MessageKind.Role ? roles.First(r => r.Id == rid).Name : kind == MessageKind.Human ? humans[0].Name : "",
                S(m["text"]), kind == MessageKind.System, Ms(m["t"]), m["retracted"]?.GetValue<bool>() == true,
                (m["seen"] as JsonArray)?.Select(x => x!.GetValue<int>()).ToArray() ?? [], false,
                (m["imgs"] as JsonArray)?.Select(x => (long)x!.GetValue<int>()).ToArray());
        }).ToList();
        return new StageSnapshot
        {
            Id = 1,
            Name = S(sc["name"]),
            Topic = S(sc["topic"]),
            ThoughtsOn = sc["thoughtsOn"]?.GetValue<bool>() != false,
            Spectate = sc["spectate"]?.GetValue<bool>() == true,
            Goal = S(sc["goal"]),
            RecapText = sc["recap"]?.GetValue<string>(),
            LimitMinutes = sc["limitMinutes"]?.GetValue<int>() ?? 0,
            StartedAt = sc["startedAt"] is JsonNode st ? Ms(st) : null,
            Roles = roles,
            Humans = humans,
            Messages = msgs,
            Docs = (sc["docs"] as JsonArray ?? []).Select(d => new SDoc(S(d!["title"]), S(d["text"]), d["all"]!.GetValue<bool>(),
                (d["vis"] as JsonArray)?.Select(x => x!.GetValue<int>()).ToArray() ?? [], (d["imgs"] as JsonArray)?.Select(x => (long)x!.GetValue<int>()).ToArray())).ToList(),
            Thoughts = (sc["thoughts"] as JsonArray ?? []).Select(t => new SThought(t!["roleId"]!.GetValue<int>(), S(t["text"]), DateTime.UnixEpoch)).ToList(),
            SelfChecks = (sc["selfChecks"] as JsonArray ?? []).Select(x => new SSelf(x!["roleId"]!.GetValue<int>(), x["p"]!.GetValue<int>(), S(x["view"]), S(x["need"]), DateTime.UnixEpoch)).ToList(),
            Hands = (sc["hands"] as JsonArray)?.Select(x => x!.GetValue<int>()).ToList() ?? [],
            Now = Ms(sc["now"]),
        };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void 提示和成品一致(string scenario, string which)
    {
        var sc = Fixture["scenarios"]!.AsArray().First(x => x!["key"]!.GetValue<string>() == scenario)!;
        var expected = KnownDifferences(sc["expected"]![which]!.GetValue<string>());
        var s = ToSnapshot(sc);
        string actual;
        if (which == "judge")
        {
            var prev = (sc["prevHandled"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToList() ?? [];
            actual = PromptBuilder.JudgePrompt(s, prev);
        }
        else
        {
            var parts = which.Split(':');
            var role = s.Role(int.Parse(parts[0]))!;
            // 隨附的圖片照成品的 collectAtt 挑（送圖上限依情境）
            var att = PromptBuilder.CollectAtt(s, role.Id, sc["imgMax"]?.GetValue<int>() ?? 0);
            if (parts.Length == 1 || parts[1] == "nudge") actual = PromptBuilder.Build(s, role, parts.Length > 1, att);
            else if (parts[1] == "att") actual = string.Join(",", att.Ids);
            else if (parts[1] == "mem") actual = PromptBuilder.MemoryPrompt(s, role);
            else if (parts[1] == "condense")
                actual = PromptBuilder.CondensePrompt(role.Name, role.Style, (role.Memory.Length > 0 ? role.Memory + "\n" : "") + "【2026/12/20 " + s.Name + "】這次會議的重點。");
            else if (parts[1] == "rep")
            {
                // rep:host:重點、rep:all:重點、rep:role:{id}:重點
                var subject = parts[2] == "role" ? "role:" + parts[3] : parts[2];
                var focus = parts[2] == "role" ? parts[4] : parts[3];
                actual = PromptBuilder.ReportPrompt(s, role, subject, focus, att);
            }
            else throw new InvalidOperationException("不認得的對照項目：" + which);
        }
        if (actual != expected)
        {
            // 指出第一個不同的行，方便查
            var a = actual.Split('\n');
            var e = expected.Split('\n');
            var i = 0;
            while (i < a.Length && i < e.Length && a[i] == e[i]) i++;
            Assert.Fail($"第 {i + 1} 行不同：\n成品：{(i < e.Length ? e[i] : "（結束）")}\nC#  ：{(i < a.Length ? a[i] : "（結束）")}");
        }
    }

    /// <summary>
    /// 刻意和成品不同的地方（見 docs/decisions.md「點名的提示」）：
    /// 點名時一律用成品受試模式的「輪到你發言了，請回應。」，不寫出是誰點名。
    /// </summary>
    private static string KnownDifferences(string expected)
        => System.Text.RegularExpressions.Regex.Replace(expected, "(?m)^\\S+點名要你發言，請回應。$", "輪到你發言了，請回應。");

    [Fact]
    public void 分析對話與整合角色的提示和成品一致()
    {
        var x = Fixture["extras"]!;
        foreach (var c in x["conv"]!.AsArray())
            Same(c!["expected"]!.GetValue<string>(), PromptBuilder.ConversationPrompt(c["text"]!.GetValue<string>()));
        static PromptBuilder.RoleFields F(JsonNode n) => new(n["persona"]!.GetValue<string>(), n["skills"]!.GetValue<string>(), n["style"]!.GetValue<string>(), n["memory"]!.GetValue<string>());
        foreach (var m in x["merge"]!.AsArray())
            Same(m!["expected"]!.GetValue<string>(), PromptBuilder.MergePrompt(m["name"]!.GetValue<string>(), F(m["role"]!), m["srcs"]!.AsArray().Select(y => F(y!)).ToList(),
                m["lines"]!.AsArray().Select(y => y!.GetValue<string>()).ToList(), m["roomName"]!.GetValue<string>(), m["pk"]!.GetValue<bool>(), "2026/12/20"));
    }

    private static void Same(string expected, string actual)
    {
        if (actual == expected) return;
        var a = actual.Split('\n');
        var e = expected.Split('\n');
        var i = 0;
        while (i < a.Length && i < e.Length && a[i] == e[i]) i++;
        Assert.Fail($"第 {i + 1} 行不同：\n成品：{(i < e.Length ? e[i] : "（結束）")}\nC#  ：{(i < a.Length ? a[i] : "（結束）")}");
    }

    [Fact]
    public void 對照資料是成品產生的()
    {
        Assert.StartsWith("claudeartifactrepo apps/multi-role-chat", Fixture["generatedFrom"]!.GetValue<string>());
        Assert.True(Cases().Count() >= 10);
        _ = JsonSerializer.Serialize(Fixture);
    }
}
