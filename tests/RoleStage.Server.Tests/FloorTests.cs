using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Tests;

/// <summary>輪流發言、點名、自評、目標判定：照成品的行為。</summary>
public class FloorTests(TestFactory f) : IClassFixture<TestFactory>
{
    private async Task<(HttpClient C, int Id, Role A, Role B)> StageAsync(int maxTurns = 8, string? goal = null)
    {
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4]);
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4]);
        var c = await f.ClientAsync(hostAccess: true);
        var s = await c.PostJson("/api/stages", new { name = "測試", topic = "討論", roleIds = new[] { a.Id, b.Id }, maxTurns, quietSeconds = 0 });
        var id = s["id"]!.GetValue<int>();
        if (goal != null) (await c.PutAsJsonAsync($"/api/stages/{id}/host/settings", new { goal, goalAuto = true })).EnsureSuccessStatusCode();
        return (c, id, a, b);
    }

    private static Task Say(HttpClient c, int id, string text, string? ext = null)
        => c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text, externalId = ext });

    private Task<List<StageMessage>> Msgs(int id) => f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id).OrderBy(m => m.Seq).ToListAsync());

    [Fact]
    public async Task 意願最高的角色發言_其他人之後再決定()
    {
        var (c, id, a, b) = await StageAsync();
        var spoke = 0;
        f.Ai.Respond = p =>
        {
            if (FakeAi.For(p, a.Name) && Interlocked.Increment(ref spoke) == 1) return FakeAi.Reply(["我先說", "第二則"], urgency: 9);
            if (FakeAi.For(p, b.Name)) return FakeAi.Reply(["我也想說"], urgency: 3, expectReply: "小林");
            return FakeAi.Silent();
        };
        await Say(c, id, "大家覺得呢");
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        var roleMsgs = ms.Where(m => m.Kind == MessageKind.Role).ToList();
        // 阿哲意願 9 先講（分兩則），接著美玲（意願 3）講，她在等真人回應，所以停下
        Assert.Equal(["我先說", "第二則", "我也想說"], roleMsgs.Select(m => m.Text).ToArray());
        Assert.Equal(a.Id, roleMsgs[0].RoleId);
        Assert.Equal(b.Id, roleMsgs[2].RoleId);

        // 用戶端用 after 取得角色的發言
        var got = await c.GetJson($"/api/stages/{id}/messages?after=1");
        Assert.Equal(3, got["items"]!.AsArray().Count);
        Assert.Equal("role", got["items"]![0]!["speaker"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task 大家都沉默時停下並通知主持人()
    {
        var (c, id, _, _) = await StageAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        await Say(c, id, "有人在嗎");
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        var sys = ms.Single(m => m.Kind == MessageKind.System);
        Assert.True(sys.HostOnly);
        Assert.Contains("大家都選擇沉默", sys.Text);
        Assert.DoesNotContain(ms, m => m.Kind == MessageKind.Role);
    }

    [Fact]
    public async Task 自動續聊有上限()
    {
        var (c, id, _, _) = await StageAsync(maxTurns: 3);
        var n = 0;
        f.Ai.Respond = _ => FakeAi.Reply(["第 " + Interlocked.Increment(ref n) + " 句"], urgency: 5, expectReply: "大家");
        await Say(c, id, "開始聊");
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        Assert.Equal(3, ms.Count(m => m.Kind == MessageKind.Role));
        Assert.Contains(ms, m => m.HostOnly && m.Text.Contains("自動續聊上限 3 輪"));

        // 「繼續」再聊一輪上限
        (await c.PostAsJsonAsync($"/api/stages/{id}/host/control", new { action = "resume" })).EnsureSuccessStatusCode();
        await f.IdleAsync(id);
        Assert.Equal(6, (await Msgs(id)).Count(m => m.Kind == MessageKind.Role));
    }

    [Fact]
    public async Task 等真人回答時不會有人插話()
    {
        var (c, id, a, b) = await StageAsync();
        f.Ai.Respond = p => FakeAi.For(p, a.Name) && !p.Contains("[" + a.Name + "（你）]")
            ? FakeAi.Reply(["小林你怎麼看？"], urgency: 8, expectReply: "小林")
            : FakeAi.Reply(["我插一句"], urgency: 2, addressedTo: "小林", finished: true);
        await Say(c, id, "我們來討論");
        await f.IdleAsync(id);
        var roleMsgs = (await Msgs(id)).Where(m => m.Kind == MessageKind.Role).ToList();
        Assert.Single(roleMsgs);
        Assert.Equal("小林你怎麼看？", roleMsgs[0].Text);
    }

    [Fact]
    public async Task 點名()
    {
        var (c, id, a, b) = await StageAsync();
        f.Ai.Respond = p => p.Contains("輪到你發言了，請回應。") && FakeAi.For(p, b.Name)
            ? FakeAi.Reply(["被點到了，我說一下"], urgency: 0, expectReply: "小林")
            : FakeAi.Silent();
        (await c.PostAsJsonAsync($"/api/stages/{id}/host/control", new { action = "nudge", roleId = b.Id })).EnsureSuccessStatusCode();
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        Assert.Contains(ms, m => m.Kind == MessageKind.Role && m.RoleId == b.Id && m.Text == "被點到了，我說一下");
        Assert.Contains(ms, m => m.HostOnly && m.Text.Contains("點名"));
    }

    [Fact]
    public async Task 自評判斷沒變就不記新的一筆()
    {
        var (c, id, a, _) = await StageAsync();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{a.Id}", new { brief = "評估對方是否可靠" })).EnsureSuccessStatusCode();
        var p = 30;
        f.Ai.Respond = pr => FakeAi.For(pr, a.Name)
            ? System.Text.Json.JsonSerializer.Serialize(new { urgency = 0, messages = Array.Empty<string>(), thought = "", selfCheck = new { progress = p += 10, view = "對方回答得很具體，看起來可靠，但還沒談到時程", need = "時程" } })
            : FakeAi.Silent();
        await Say(c, id, "第一句");
        await f.IdleAsync(id);
        await Say(c, id, "第二句");
        await f.IdleAsync(id);
        var list = await f.DbAsync(db => db.SelfChecks.Where(x => x.StageId == id).ToListAsync());
        // 第二次只有數字變了，判斷一樣：保留舊的那筆（只有數字變是漂移）
        Assert.Single(list);
        Assert.Equal(40, list[0].Progress);
    }

    [Fact]
    public async Task 目標達成只通知主持人_不結束()
    {
        var (c, id, _, _) = await StageAsync(goal: "雙方同意下週再談");
        f.Ai.Respond = p => FakeAi.IsJudge(p)
            ? """{"done":true,"progress":100,"handled":["雙方同意下週再談"],"missing":[],"newly":["雙方同意下週再談"],"reason":"兩人都說好"}"""
            : FakeAi.Silent();
        await Say(c, id, "那就下週再談吧");
        await TestFactory.Until(async () => (await Msgs(id)).Any(m => m.Text.StartsWith("目標判定：全部達成")), what: "目標判定");
        await f.IdleAsync(id);
        var s = await f.DbAsync(db => db.Stages.FirstAsync(x => x.Id == id));
        Assert.Equal(StageStatus.Open, s.Status);
        var notice = (await Msgs(id)).Single(m => m.Text.StartsWith("目標判定"));
        Assert.True(notice.HostOnly);
        // 用戶端看不到
        var pub = await c.GetJson($"/api/stages/{id}/messages");
        Assert.DoesNotContain(pub["items"]!.AsArray(), m => m!["text"]!.GetValue<string>().Contains("目標判定"));
        // 全部達成後不再自動判定
        var judged = f.Ai.Prompts.Count(FakeAi.IsJudge);
        await Say(c, id, "還有別的事嗎");
        await f.IdleAsync(id);
        Assert.Equal(judged, f.Ai.Prompts.Count(FakeAi.IsJudge));
    }

    [Fact]
    public async Task 重複的訊息編號只記一次()
    {
        var (c, id, _, _) = await StageAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        var r1 = await c.PostAsJsonAsync($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "哈囉", externalId = "chatnow-1" });
        var r2 = await c.PostAsJsonAsync($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "哈囉", externalId = "chatnow-1" });
        Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        await f.IdleAsync(id);
        Assert.Single((await Msgs(id)).Where(m => m.Kind == MessageKind.Human));
    }

    [Fact]
    public async Task AI_全部失敗時暫停()
    {
        var (c, id, _, _) = await StageAsync();
        f.Ai.Respond = _ => "!down";
        await Say(c, id, "嗨");
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        Assert.Contains(ms, m => m.HostOnly && m.Text.StartsWith("無法呼叫 AI"));
        var st = f.Services.GetService(typeof(StageEngine)) as StageEngine;
        Assert.True(st!.State(id).Paused);
        var logs = await f.DbAsync(db => db.PromptLogs.Where(l => l.StageId == id).ToListAsync());
        Assert.All(logs, l => Assert.NotNull(l.Error));
    }

    [Fact]
    public async Task 長輪詢等到角色發言()
    {
        var (c, id, a, _) = await StageAsync();
        f.Ai.DelayMs = 300;
        f.Ai.Respond = p => FakeAi.For(p, a.Name) ? FakeAi.Reply(["慢慢想好了"], urgency: 5, expectReply: "小林") : FakeAi.Silent();
        try
        {
            await Say(c, id, "想一下再回答");
            var got = await c.GetJson($"/api/stages/{id}/messages?after=1&wait=10");
            Assert.Equal("慢慢想好了", got["items"]![0]!["text"]!.GetValue<string>());
        }
        finally
        {
            f.Ai.DelayMs = 0;
            await f.IdleAsync(id);
        }
    }

    [Fact]
    public async Task 多位真人都出現在提示裡()
    {
        var (c, id, a, _) = await StageAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        await c.PutAsJsonAsync($"/api/stages/{id}/humans/u2", new { externalId = "u2", name = "阿明", identity = "業務" });
        await Say(c, id, "我們兩個都在");
        await f.IdleAsync(id);
        var prompt = f.Ai.Prompts.Last(p => FakeAi.For(p, a.Name));
        Assert.Contains("真人參與者：「阿明」（業務）、「小林」", prompt.Replace("「小林」、「阿明」（業務）", "「阿明」（業務）、「小林」"));
        Assert.Contains("【和真人說話】", prompt);
    }
}
