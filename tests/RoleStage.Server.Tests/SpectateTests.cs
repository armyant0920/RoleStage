using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>主持方旁觀（成品 beta.30／beta.33）與角色精簡思考。</summary>
public class SpectateTests(TestFactory f) : IClassFixture<TestFactory>
{
    private async Task<(HttpClient C, int Id, Role A, Role B)> StageAsync(int maxTurns = 4, bool thinkLite = false)
    {
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4]);
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4]);
        var c = await f.ClientAsync(hostAccess: true);
        var id = (await c.PostJson("/api/stages", new { name = "茶水間", roleIds = new[] { a.Id, b.Id }, quietSeconds = 0, maxTurns }))["id"]!.GetValue<int>();
        await f.DbAsync(async db => { var s = await db.Stages.FirstAsync(x => x.Id == id); s.Spectate = true; s.ThinkLite = thinkLite; s.LimitMinutes = 30; await db.SaveChangesAsync(); return 0; });
        return (c, id, a, b);
    }

    private Task Narrate(HttpClient c, int id, string text) => c.PostAsJsonAsync($"/api/stages/{id}/host/narrate", new { text });

    private Task<List<StageMessage>> Msgs(int id) => f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id).OrderBy(m => m.Seq).ToListAsync());

    [Fact]
    public async Task 旁觀_提示不列真人_要回答_wrapUp_不會停下來等真人()
    {
        var (c, id, a, b) = await StageAsync(maxTurns: 3);
        // 角色說「在等主持人回答」也不會停：旁觀時沒有真人會來
        var n = 0;
        f.Ai.Respond = p => FakeAi.Reply(["第" + Interlocked.Increment(ref n) + "句"], urgency: 5, expectReply: "主持人", addressedTo: "主持人");
        await Narrate(c, id, "咖啡機剛煮好一壺。");
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        Assert.Equal(3, ms.Count(m => m.Kind == MessageKind.Role));
        Assert.Contains(ms, m => m.Text.StartsWith("已達自動續聊上限 3 輪", StringComparison.Ordinal));
        var prompt = f.Ai.Prompts.Last(p => FakeAi.For(p, a.Name));
        Assert.Contains("這個場景裡沒有真人參與者", prompt);
        Assert.Contains("\"wrapUp\": true 或 false", prompt);
        Assert.DoesNotContain("【和真人說話】", prompt);
        // 限時從第一則旁白開始計時
        Assert.NotNull(await f.DbAsync(db => db.Stages.Where(x => x.Id == id).Select(x => x.StartedAt).SingleAsync()));
    }

    [Fact]
    public async Task 在場角色都覺得可以告一段落時停下()
    {
        var (c, id, _, _) = await StageAsync(maxTurns: 8);
        f.Ai.Respond = p => FakeAi.Reply(["好，就這樣"], urgency: 5, wrapUp: true);
        await Narrate(c, id, "下班時間到了。");
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        Assert.Contains(ms, m => m.HostOnly && m.Text.StartsWith("在場的角色都覺得這段對話可以先告一段落", StringComparison.Ordinal));
        Assert.True(ms.Count(m => m.Kind == MessageKind.Role) < 8);
    }

    [Fact]
    public async Task 全場都不想說時_請最久沒說話的人接話()
    {
        var (c, id, a, b) = await StageAsync(maxTurns: 1);
        // 一般判斷時都不想說；被請發言（點名提示）時阿哲回答
        f.Ai.Respond = p => p.Contains("輪到你發言了，請回應。") && FakeAi.For(p, a.Name) ? FakeAi.Reply(["那我先說"], urgency: 5)
            : p.Contains("輪到你發言了，請回應。") ? FakeAi.Reply(["我也說"], urgency: 5) : FakeAi.Silent();
        // 美玲剛說過話，阿哲最久沒說
        await c.PostAsJsonAsync($"/api/stages/{id}/host/puppet", new { roleId = b.Id, text = "我先喝口咖啡" });
        await f.IdleAsync(id);
        var ms = await Msgs(id);
        Assert.Contains(ms, m => m.Kind == MessageKind.Role && m.RoleId == a.Id && m.Text == "那我先說");
        Assert.DoesNotContain(ms, m => m.Text.Contains("等主持人發言"));
    }

    [Fact]
    public async Task 精簡思考只用在角色的發言判斷()
    {
        var (c, id, a, _) = await StageAsync(maxTurns: 1, thinkLite: true);
        while (f.Ai.Efforts.TryDequeue(out _)) { }
        f.Ai.Respond = _ => FakeAi.Silent();
        await Narrate(c, id, "開始。");
        await f.IdleAsync(id);
        Assert.NotEmpty(f.Ai.Efforts);
        Assert.All(f.Ai.Efforts, e => Assert.Equal("low", e));
        // 報告不帶 effort
        while (f.Ai.Efforts.TryDequeue(out _)) { }
        f.Ai.Respond = _ => "報告";
        await c.PostJson($"/api/stages/{id}/host/reports", new { subject = "all", roleIds = new[] { a.Id } });
        Assert.All(f.Ai.Efforts, e => Assert.Null(e));
    }
}
