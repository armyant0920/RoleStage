using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>邀請連結（參與者、觀察員）、他們看得到什麼、耳語。</summary>
public class InviteTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string APersona = "阿哲的秘密人格：其實想跳槽", ABrief = "阿哲的交代：一定要拿到預算", AThought = "阿哲心裡想：美玲根本不懂技術",
        BPersona = "美玲的秘密人格：其實很欣賞阿哲", BBrief = "美玲的交代：拖到下季", BThought = "美玲心裡想：今天先不表態", Doc = "只給阿哲的資料：壓測報告";

    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private async Task<(HttpClient Host, int Id, Role A, Role B)> StageAsync()
    {
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4], persona: APersona);
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4], persona: BPersona);
        var c = await f.ClientAsync(hostAccess: true);
        var id = (await c.PostJson("/api/stages", new { name = "預算會議", roleIds = new[] { a.Id, b.Id }, quietSeconds = 0, maxTurns = 1 }))["id"]!.GetValue<int>();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{a.Id}", new { brief = ABrief })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{b.Id}", new { brief = BBrief })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/documents", new[] { new { title = "壓測", text = Doc, visibleToAll = false, visibleRoleIds = new[] { a.Id } } })).EnsureSuccessStatusCode();
        f.Ai.Respond = p => FakeAi.For(p, a.Name) ? FakeAi.Reply(["要先買"], urgency: 8, thought: AThought)
            : FakeAi.For(p, b.Name) ? FakeAi.Reply(["再等等"], urgency: 3, thought: BThought) : FakeAi.Silent();
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "王經理" }, text = "開始吧" });
        await f.IdleAsync(id);
        return (c, id, a, b);
    }

    private async Task<HttpClient> JoinAsync(string url, string? name = null)
    {
        var g = Browser();
        var path = new Uri(url).PathAndQuery;
        var page = await g.GetStringAsync(path);
        Assert.Contains("加入", page);
        var t = Uri.UnescapeDataString(path.Split("t=")[1]);
        var r = await Html.PostFormAsync(g, path, "/join", new() { ["T"] = t, ["Name"] = name ?? "" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        g.DefaultRequestHeaders.Add("X-RoleStage", "1");
        return g;
    }

    [Fact]
    public async Task 參與者只看得到公開內容_可以發言_撤銷後進不來()
    {
        var (host, id, a, b) = await StageAsync();
        var inv = await host.PostJson($"/api/stages/{id}/host/invites", new { kind = "Participant", name = "小陳" });
        var g = await JoinAsync(inv["url"]!.GetValue<string>(), "陳同學");
        Assert.Equal(HttpStatusCode.OK, (await g.GetAsync("/chat/" + id)).StatusCode);
        var view = await g.GetStringAsync($"/api/stages/{id}/guest");
        foreach (var secret in new[] { APersona, ABrief, AThought, BPersona, BBrief, BThought, Doc }) Assert.DoesNotContain(secret, view);
        Assert.Contains("要先買", view);
        var v = JsonNode.Parse(view)!;
        Assert.Equal("participant", v["me"]!["kind"]!.GetValue<string>());
        Assert.Null(v["private"]);
        // 主持頁、主持人 API、管理頁都進不去
        Assert.Equal(HttpStatusCode.NotFound, (await g.GetAsync("/host/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await g.GetAsync($"/api/stages/{id}/host")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await g.GetAsync("/roles")).StatusCode);
        // 發言：以真人身分進到提示
        f.Ai.Respond = _ => FakeAi.Silent();
        (await g.PostAsJsonAsync($"/api/stages/{id}/guest/messages", new { text = "我是新來的" })).EnsureSuccessStatusCode();
        await f.IdleAsync(id);
        var prompt = f.Ai.Prompts.Last(p => FakeAi.For(p, a.Name));
        Assert.Contains("[陳同學] 我是新來的", prompt);
        Assert.Contains("陳同學（真人）", prompt);
        var msgs = (await g.GetJson($"/api/stages/{id}/guest"))["items"]!.AsArray();
        var mine = msgs.Last(m => m!["mine"]!.GetValue<bool>())!;
        Assert.Equal("我是新來的", mine["text"]!.GetValue<string>());
        // 收回自己的訊息；不能收回別人的
        Assert.Equal(HttpStatusCode.NoContent, (await g.PostAsync($"/api/stages/{id}/guest/messages/{mine["seq"]}/retract", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await g.PostAsync($"/api/stages/{id}/guest/messages/1/retract", null)).StatusCode);
        // 不能耳語
        Assert.Equal(HttpStatusCode.Forbidden, (await g.PostAsJsonAsync($"/api/stages/{id}/guest/whisper", new { text = "x" })).StatusCode);
        // 別的場次進不去
        var (_, other, _, _) = await StageAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await g.GetAsync($"/api/stages/{other}/guest")).StatusCode);
        // 撤銷後立刻進不去，也標成不在場
        var invId = inv["invite"]!["id"]!.GetValue<long>();
        (await host.DeleteAsync($"/api/stages/{id}/host/invites/{invId}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await g.GetAsync($"/api/stages/{id}/guest")).StatusCode);
        Assert.False(await f.DbAsync(db => db.StageHumans.Where(h => h.StageId == id && h.ExternalId == "inv" + invId).Select(h => h.Present).SingleAsync()));
        Assert.Contains("連結無效", await Browser().GetStringAsync(new Uri(inv["url"]!.GetValue<string>()).PathAndQuery));
    }

    [Fact]
    public async Task 觀察員只看得到自己角色的私密內容_耳語只給那個角色()
    {
        var (host, id, a, b) = await StageAsync();
        var inv = await host.PostJson($"/api/stages/{id}/host/invites", new { kind = "Observer", roleId = a.Id, name = "評審甲" });
        var g = await JoinAsync(inv["url"]!.GetValue<string>());
        var view = await g.GetStringAsync($"/api/stages/{id}/guest");
        foreach (var mine in new[] { APersona, ABrief, AThought, Doc }) Assert.Contains(mine, view);
        foreach (var other in new[] { BPersona, BBrief, BThought }) Assert.DoesNotContain(other, view);
        Assert.Equal(HttpStatusCode.Forbidden, (await g.PostAsJsonAsync($"/api/stages/{id}/guest/messages", new { text = "x" })).StatusCode);

        // 只影響下一次發言的耳語：進到阿哲的下一次提示，美玲的看不到；阿哲發言後清掉
        (await g.PostAsJsonAsync($"/api/stages/{id}/guest/whisper", new { text = "問他有沒有實際壓測過", once = true })).EnsureSuccessStatusCode();
        f.Ai.Respond = p => FakeAi.For(p, a.Name) ? FakeAi.Reply(["那壓測呢"], urgency: 8) : FakeAi.Silent();
        await host.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "王經理" }, text = "繼續" });
        await f.IdleAsync(id);
        Assert.Contains("你此刻特別想做的事（只有你知道，用你自己的方式決定怎麼做）：問他有沒有實際壓測過", f.Ai.Prompts.Last(p => FakeAi.For(p, a.Name)));
        Assert.DoesNotContain("問他有沒有實際壓測過", f.Ai.Prompts.Last(p => FakeAi.For(p, b.Name)));
        Assert.Equal("", await f.DbAsync(db => db.StageRoles.Where(r => r.StageId == id && r.RoleId == a.Id).Select(r => r.Whispers).SingleAsync()));
        var logs = await f.DbAsync(db => db.PromptLogs.Where(l => l.StageId == id && l.Purpose == PromptPurpose.Role).ToListAsync());
        Assert.All(logs, l => Assert.Equal("", l.Leaks));
        // 之後都記得的耳語：接在私下交代後面
        (await g.PostAsJsonAsync($"/api/stages/{id}/guest/whisper", new { text = "不要讓步", once = false })).EnsureSuccessStatusCode();
        Assert.Equal(ABrief + "\n不要讓步", await f.DbAsync(db => db.StageRoles.Where(r => r.StageId == id && r.RoleId == a.Id).Select(r => r.Brief).SingleAsync()));
        // 主持人看得到耳語紀錄（只有主持人看得到的系統訊息），用戶端與參與者看不到
        Assert.Contains((await host.GetJson($"/api/stages/{id}/host"))["messages"]!.AsArray(), m => m!["text"]!.GetValue<string>().Contains("評審甲 對 " + a.Name + " 耳語"));
        Assert.DoesNotContain("耳語", await host.GetStringAsync($"/api/stages/{id}/messages"));
        var w = JsonNode.Parse(await g.GetStringAsync($"/api/stages/{id}/guest"))!["private"]!["whispers"]!.AsArray();
        Assert.Equal(2, w.Count);
    }

    [Fact]
    public void 洩漏檢查_別的角色的耳語()
    {
        var s = new RoleStage.Server.Engine.StageSnapshot
        {
            Roles = [new(1, "甲", [], "#000", "default", "", "", "", "", "", false, ["只給甲的耳語內容"]), new(2, "乙", [], "#000", "default", "", "", "", "", "", false)],
        };
        Assert.Contains("甲的耳語", RoleStage.Server.Engine.LeakCheck.Find("……只給甲的耳語內容……", 2, s));
        Assert.Empty(RoleStage.Server.Engine.LeakCheck.Find("……只給甲的耳語內容……", 1, s));
    }

    [Fact]
    public async Task 旁觀的場次不能邀請參與者_觀察員要選角色()
    {
        var (host, id, _, _) = await StageAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PostAsJsonAsync($"/api/stages/{id}/host/invites", new { kind = "Observer" })).StatusCode);
        await f.DbAsync(async db => { var s = await db.Stages.FirstAsync(x => x.Id == id); s.Spectate = true; await db.SaveChangesAsync(); return 0; });
        Assert.Equal(HttpStatusCode.Conflict, (await host.PostAsJsonAsync($"/api/stages/{id}/host/invites", new { kind = "Participant" })).StatusCode);
        // 一般用戶端（沒有主持權限）不能產生邀請
        var plain = await f.ClientAsync("一般");
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsJsonAsync($"/api/stages/{id}/host/invites", new { kind = "Participant" })).StatusCode);
    }
}
