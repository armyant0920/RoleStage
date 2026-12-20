using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Tests;

/// <summary>
/// 隔離：每個角色只拿到允許看到的資訊；用戶端拿不到私密內容；用戶端之間互相看不到。
/// 改到提示組裝、可見範圍、內心獨白、自評、目標判定時，這些測試必須全綠。
/// </summary>
public class IsolationTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string APersona = "甲的祕密人格：曾經在競爭對手公司待過三年";
    private const string AStyle = "甲的祕密習慣：講到預算就會壓低聲音";
    private const string AMemory = "甲的祕密記憶：上次會議被主管當眾否決";
    private const string ABrief = "甲的私下交代：一定要讓對方先開價，不要自己先說數字";
    private const string BBrief = "乙的私下交代：底價是八十萬，絕對不能透露";
    private const string ADoc = "只給甲看的資料：對方公司本季營收衰退百分之十二";
    private const string AThought = "甲的內心獨白：乙看起來很緊張，應該可以再壓一點";
    private const string ASelf = "甲的自評：對方還沒開價，我也還沒透露任何數字";

    private async Task<(HttpClient Client, int Stage, Role A, Role B)> SetupAsync()
    {
        var a = await f.AddRoleAsync("甲" + Guid.NewGuid().ToString("N")[..4], persona: APersona, style: AStyle, memory: AMemory);
        var b = await f.AddRoleAsync("乙" + Guid.NewGuid().ToString("N")[..4], persona: "乙的人格：剛升上業務主管", style: "說話很快");
        var c = await f.ClientAsync(hostAccess: true);
        var s = await c.PostJson("/api/stages", new { name = "議價", topic = "雙方議價", roleIds = new[] { a.Id, b.Id }, humans = new[] { new { externalId = "u1", name = "小林" } } });
        var id = s["id"]!.GetValue<int>();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{a.Id}", new { brief = ABrief })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{b.Id}", new { brief = BBrief })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/documents", new[]
        {
            new { title = "甲的資料", text = ADoc, visibleToAll = false, visibleRoleIds = new[] { a.Id } },
            new { title = "公開資料", text = "雙方去年合作過一次，金額五十萬。", visibleToAll = true, visibleRoleIds = Array.Empty<int>() },
        })).EnsureSuccessStatusCode();
        return (c, id, a, b);
    }

    [Fact]
    public async Task 角色只看得到自己的私密內容()
    {
        var (c, id, a, b) = await SetupAsync();
        f.Ai.Respond = p => FakeAi.For(p, a.Name)
            ? FakeAi.Reply(["我們先聽聽你們的想法"], urgency: 7, thought: AThought, selfCheck: new { progress = 20, view = ASelf, need = "對方的報價" })
            : FakeAi.Silent("乙的內心獨白：不知道對方底線在哪裡呢");
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "大家好，開始吧" });
        await TestFactory.Until(async () => await f.DbAsync(db => db.Thoughts.AnyAsync(t => t.StageId == id && t.RoleId == a.Id)), what: "甲的內心獨白");
        await f.IdleAsync(id);

        // 第二輪：乙的提示裡不能有甲的任何私密內容
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "乙你先說" });
        await f.IdleAsync(id);
        var snap = await f.DbAsync(db => StageSnapshot.LoadAsync(db, id, DateTime.UtcNow, default));
        var bPrompt = PromptBuilder.Build(snap!, snap!.Role(b.Id)!, false);
        var aPrompt = PromptBuilder.Build(snap, snap.Role(a.Id)!, false);
        foreach (var secret in new[] { APersona, AStyle, AMemory, ABrief, ADoc, AThought, ASelf })
        {
            Assert.DoesNotContain(secret, bPrompt);
            Assert.Contains(secret, aPrompt);
        }
        Assert.DoesNotContain(BBrief, aPrompt);
        Assert.Contains(BBrief, bPrompt);
        Assert.Contains("雙方去年合作過一次", bPrompt);
        Assert.Empty(LeakCheck.Find(bPrompt, b.Id, snap));
        Assert.Empty(LeakCheck.Find(aPrompt, a.Id, snap));

        // 實際送出的每一份提示都通過洩漏檢查
        var logs = await f.DbAsync(db => db.PromptLogs.Where(l => l.StageId == id).ToListAsync());
        Assert.NotEmpty(logs);
        Assert.All(logs, l => Assert.Equal("", l.Leaks));
        foreach (var l in logs.Where(l => l.RoleId == b.Id))
            foreach (var secret in new[] { APersona, ABrief, ADoc, AThought, ASelf })
                Assert.DoesNotContain(secret, l.Prompt);
    }

    [Fact]
    public async Task 洩漏檢查抓得到別人的私密內容()
    {
        var (_, id, a, b) = await SetupAsync();
        var snap = await f.DbAsync(db => StageSnapshot.LoadAsync(db, id, DateTime.UtcNow, default));
        var hits = LeakCheck.Find("……" + ABrief + "……" + APersona + "……" + ADoc, b.Id, snap!);
        Assert.Contains(a.Name + "的私下交代", hits);
        Assert.Contains(a.Name + "的人格與背景", hits);
        Assert.Contains(hits, h => h.StartsWith("沒給他看的資料"));
        Assert.Empty(LeakCheck.Find("……" + ABrief + "……" + ADoc, a.Id, snap!));
    }

    [Fact]
    public async Task 目標判定看不到任何私密內容()
    {
        var (c, id, _, _) = await SetupAsync();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/settings", new { goal = "雙方談出價格" })).EnsureSuccessStatusCode();
        f.Ai.Respond = p => FakeAi.IsJudge(p) ? """{"done":false,"progress":10,"handled":[],"missing":["價格"],"reason":"還沒談"}""" : FakeAi.Silent(AThought);
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "開始" });
        await f.IdleAsync(id);
        (await c.PostAsJsonAsync($"/api/stages/{id}/host/control", new { action = "checkGoal" })).EnsureSuccessStatusCode();
        await TestFactory.Until(async () => await f.DbAsync(db => db.PromptLogs.AnyAsync(l => l.StageId == id && l.Purpose == PromptPurpose.Judge)), what: "目標判定");
        var judge = await f.DbAsync(db => db.PromptLogs.Where(l => l.StageId == id && l.Purpose == PromptPurpose.Judge).Select(l => l.Prompt).FirstAsync());
        foreach (var secret in new[] { APersona, ABrief, BBrief, ADoc, AThought })
            Assert.DoesNotContain(secret, judge);
    }

    [Fact]
    public async Task 用戶端拿不到私密內容()
    {
        var (_, id, a, _) = await SetupAsync();
        // 沒有主持權限的用戶端（例如 ChatNow）：重新以一個普通用戶端建立同樣內容的場次
        var plain = await f.ClientAsync("普通用戶端");
        var s = await plain.PostJson("/api/stages", new { name = "普通", roleIds = new[] { a.Id } });
        var sid = s["id"]!.GetValue<int>();
        var host = await plain.PutAsJsonAsync($"/api/stages/{sid}/host/roles/{a.Id}", new { brief = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, host.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync($"/api/stages/{sid}/host")).StatusCode);

        f.Ai.Respond = p => FakeAi.Reply(["好的"], urgency: 5, thought: AThought);
        await plain.PostJson($"/api/stages/{sid}/messages", new { human = new { externalId = "u9", name = "阿明" }, text = "嗨" });
        await f.IdleAsync(sid);
        var all = (await plain.GetAsync($"/api/stages/{sid}")).Content.ReadAsStringAsync().Result
                  + await (await plain.GetAsync($"/api/stages/{sid}/messages")).Content.ReadAsStringAsync()
                  + await (await plain.GetAsync("/api/roles")).Content.ReadAsStringAsync();
        foreach (var secret in new[] { APersona, AStyle, AMemory, AThought })
            Assert.DoesNotContain(secret, all);
        Assert.Contains("好的", all);
        // 主持人專用的系統訊息不會給用戶端
        var msgs = await plain.GetJson($"/api/stages/{sid}/messages");
        Assert.All(msgs["items"]!.AsArray(), m => Assert.NotEqual("System", m!["kind"]!.GetValue<string>()));
    }

    [Fact]
    public async Task 用戶端之間看不到彼此的場次()
    {
        var (c1, id, _, _) = await SetupAsync();
        var c2 = await f.ClientAsync("另一個用戶端", hostAccess: true);
        Assert.Equal(HttpStatusCode.NotFound, (await c2.GetAsync($"/api/stages/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c2.GetAsync($"/api/stages/{id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c2.GetAsync($"/api/stages/{id}/host")).StatusCode);
        var r = await c2.PostAsJsonAsync($"/api/stages/{id}/messages", new { human = new { externalId = "x", name = "x" }, text = "闖入" });
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        var list = await c2.GetJson("/api/stages");
        Assert.DoesNotContain(list.AsArray(), s => s!["id"]!.GetValue<int>() == id);
        Assert.Equal(HttpStatusCode.OK, (await c1.GetAsync($"/api/stages/{id}")).StatusCode);
    }

    [Fact]
    public async Task 收回的訊息只有看過的角色記得()
    {
        var (c, id, a, b) = await SetupAsync();
        const string Secret = "我們的預算上限其實是一百二十萬元整";
        // 第一則訊息時只問甲（乙靜音）
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{b.Id}", new { muted = true })).EnsureSuccessStatusCode();
        f.Ai.Respond = _ => FakeAi.Silent();
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = Secret, externalId = "m-1" });
        await f.IdleAsync(id);
        (await c.PostAsync($"/api/stages/{id}/messages/m-1/retract", null)).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{b.Id}", new { muted = false })).EnsureSuccessStatusCode();

        var snap = await f.DbAsync(db => StageSnapshot.LoadAsync(db, id, DateTime.UtcNow, default));
        var aPrompt = PromptBuilder.Build(snap!, snap!.Role(a.Id)!, false);
        var bPrompt = PromptBuilder.Build(snap, snap.Role(b.Id)!, false);
        Assert.Contains(Secret, aPrompt);
        Assert.Contains("【被收回的訊息】", aPrompt);
        Assert.DoesNotContain(Secret, bPrompt);
        Assert.Contains("（收回了一則訊息）", bPrompt);
        Assert.Empty(LeakCheck.Find(bPrompt, b.Id, snap));
        Assert.Contains("收回前他沒看過的訊息", LeakCheck.Find(aPrompt, b.Id, snap));

        // 用戶端拿到的訊息不含原文
        var msgs = await c.GetJson($"/api/stages/{id}/messages");
        var m = msgs["items"]!.AsArray().First(x => x!["externalId"]?.GetValue<string>() == "m-1")!;
        Assert.True(m["retracted"]!.GetValue<bool>());
        Assert.Equal("", m["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task 刪除場次就真的刪除()
    {
        var (c, id, a, _) = await SetupAsync();
        f.Ai.Respond = p => FakeAi.Reply(["好"], urgency: 5, thought: AThought, selfCheck: new { progress = 10, view = ASelf, need = "" });
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "開始" });
        await f.IdleAsync(id);
        Assert.True(await f.DbAsync(db => db.PromptLogs.AnyAsync(l => l.StageId == id)));
        (await c.DeleteAsync($"/api/stages/{id}")).EnsureSuccessStatusCode();
        await f.DbAsync(async db =>
        {
            Assert.False(await db.Stages.AnyAsync(s => s.Id == id));
            Assert.False(await db.StageMessages.AnyAsync(s => s.StageId == id));
            Assert.False(await db.Thoughts.AnyAsync(s => s.StageId == id));
            Assert.False(await db.SelfChecks.AnyAsync(s => s.StageId == id));
            Assert.False(await db.PromptLogs.AnyAsync(s => s.StageId == id));
            Assert.False(await db.StageDocuments.AnyAsync(s => s.StageId == id));
            Assert.False(await db.StageRoles.AnyAsync(s => s.StageId == id));
            return 0;
        });
        Assert.True(await f.DbAsync(db => db.Roles.AnyAsync(r => r.Id == a.Id)));
    }
}
