using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>散會寫入記憶、整理記憶、角色版本紀錄、觀察報告。</summary>
public class MeetingTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string BPersona = "美玲的秘密人格：其實準備離職", BBrief = "美玲的私下交代：一定要拖延決定", BThought = "美玲心裡想：阿哲根本不懂財務";

    private async Task<(HttpClient C, int Id, Role A, Role B)> StageAsync()
    {
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4], persona: "後端工程師", memory: "上次採購被砍預算");
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4], persona: BPersona);
        var c = await f.ClientAsync(hostAccess: true);
        var s = await c.PostJson("/api/stages", new { name = "採購會議", roleIds = new[] { a.Id, b.Id }, quietSeconds = 0, maxTurns = 1 });
        var id = s["id"]!.GetValue<int>();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{b.Id}", new { brief = BBrief })).EnsureSuccessStatusCode();
        f.Ai.Respond = p => FakeAi.For(p, b.Name) ? FakeAi.Reply(["先看預算"], urgency: 8, thought: BThought) : FakeAi.Silent();
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "王經理" }, text = "大家說說看法" });
        await f.IdleAsync(id);
        return (c, id, a, b);
    }

    [Fact]
    public async Task 散會後寫入記憶_先存一版_加上日期與場次名稱()
    {
        var (c, id, a, b) = await StageAsync();
        f.Ai.Respond = p => p.StartsWith("你是「" + a.Name + "」。", StringComparison.Ordinal) ? "美玲一直拖，我不爽。" : "（不該用到）";
        var drafts = (await c.PostJson($"/api/stages/{id}/host/memories/drafts", new { roleIds = new[] { a.Id } })).AsArray();
        Assert.Single(drafts);
        Assert.Equal("美玲一直拖，我不爽。", drafts[0]!["text"]!.GetValue<string>());
        // 記憶草稿的提示只有自己的內容：看不到美玲的人格、交代、內心想法
        var prompt = f.Ai.Prompts.Last(p => p.StartsWith("你是「" + a.Name + "」。", StringComparison.Ordinal));
        foreach (var secret in new[] { BPersona, BBrief, BThought }) Assert.DoesNotContain(secret, prompt);
        Assert.Contains("先看預算", prompt);

        var r = await c.PostJson($"/api/stages/{id}/host/memories", new { items = new[] { new { roleId = a.Id, text = "改過的：美玲一直拖。" } } });
        Assert.Equal(1, r["saved"]!.GetValue<int>());
        var role = await f.DbAsync(db => db.Roles.FirstAsync(x => x.Id == a.Id));
        Assert.StartsWith("上次採購被砍預算\n【", role.Memory);
        Assert.EndsWith(" 採購會議】改過的：美玲一直拖。", role.Memory);
        var v = await f.DbAsync(db => db.RoleVersions.Where(x => x.RoleId == a.Id).ToListAsync());
        Assert.Single(v);
        Assert.Equal("上次採購被砍預算", v[0].Memory);
        Assert.Equal("散會寫入記憶前（採購會議）", v[0].Reason);
        var logs = await f.DbAsync(db => db.PromptLogs.Where(l => l.StageId == id && l.Purpose == PromptPurpose.Memory).ToListAsync());
        Assert.All(logs, l => Assert.Equal("", l.Leaks));
    }

    [Fact]
    public async Task 記憶太長時請_AI_整理_整理前也存一版()
    {
        var (c, id, a, _) = await StageAsync();
        await f.DbAsync(async db => { var r = await db.Roles.FirstAsync(x => x.Id == a.Id); r.Memory = new string('舊', 690); await db.SaveChangesAsync(); return 0; });
        f.Ai.Respond = p => p.StartsWith("以下是「" + a.Name + "」的第一人稱記憶", StringComparison.Ordinal) ? "整理後的記憶" : "（不該用到）";
        var r = await c.PostJson($"/api/stages/{id}/host/memories", new { items = new[] { new { roleId = a.Id, text = "這次的重點" } } });
        Assert.Equal(1, r["condensed"]!.GetValue<int>());
        var role = await f.DbAsync(db => db.Roles.FirstAsync(x => x.Id == a.Id));
        Assert.Equal("整理後的記憶", role.Memory);
        var reasons = await f.DbAsync(db => db.RoleVersions.Where(x => x.RoleId == a.Id).OrderBy(x => x.Id).Select(x => x.Reason).ToListAsync());
        Assert.Equal(["散會寫入記憶前（採購會議）", "整理記憶前（未壓縮）"], reasons);
    }

    [Fact]
    public async Task 版本紀錄最多十版_可以還原()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var role = await f.AddRoleAsync("版本角色" + Guid.NewGuid().ToString("N")[..4], persona: "第0版");
        for (var i = 1; i <= 12; i++)
        {
            var r = await Html.PostFormAsync(b, "/roles/edit/" + role.Id, "/roles/edit/" + role.Id, new() { ["Role.Name"] = role.Name, ["Role.Persona"] = "第" + i + "版", ["Role.Tier"] = "default" });
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        }
        var vs = await f.DbAsync(db => db.RoleVersions.Where(x => x.RoleId == role.Id).OrderBy(x => x.Id).ToListAsync());
        Assert.Equal(10, vs.Count);
        Assert.Equal("第2版", vs[0].Persona);
        Assert.Equal("第11版", vs[^1].Persona);
        Assert.All(vs, v => Assert.Equal("手動編輯前", v.Reason));
        // 沒有改內容的儲存不存版本
        await Html.PostFormAsync(b, "/roles/edit/" + role.Id, "/roles/edit/" + role.Id, new() { ["Role.Name"] = role.Name, ["Role.Persona"] = "第12版", ["Role.Tier"] = "default" });
        Assert.Equal(10, await f.DbAsync(db => db.RoleVersions.CountAsync(x => x.RoleId == role.Id)));

        var page = await b.GetStringAsync("/roles/edit/" + role.Id);
        Assert.Contains("版本紀錄（10）", page);
        var back = await Html.PostFormAsync(b, "/roles/edit/" + role.Id, "/roles/edit/" + role.Id + "?handler=restore", new() { ["versionId"] = vs[0].Id.ToString() });
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        var now = await f.DbAsync(db => db.Roles.FirstAsync(x => x.Id == role.Id));
        Assert.Equal("第2版", now.Persona);
        var last = await f.DbAsync(db => db.RoleVersions.Where(x => x.RoleId == role.Id).OrderByDescending(x => x.Id).FirstAsync());
        Assert.Equal(("還原前", "第12版"), (last.Reason, last.Persona));
    }

    private HttpClient Browser() => f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task 觀察報告各自獨立_存起來_刪除場次時一起刪()
    {
        var (c, id, a, b) = await StageAsync();
        f.Ai.Respond = p => p.StartsWith("你是「" + a.Name + "」。你剛參加完", StringComparison.Ordinal) ? "阿哲的報告"
            : p.StartsWith("你是「" + b.Name + "」。你剛參加完", StringComparison.Ordinal) ? "!down" : "（不該用到）";
        var res = (await c.PostJson($"/api/stages/{id}/host/reports", new { subject = "human:u1", focus = "被質疑時的反應" })).AsArray();
        Assert.Equal(2, res.Count);
        var ra = res.First(x => x!["roleId"]!.GetValue<int>() == a.Id)!;
        Assert.Equal("阿哲的報告", ra["text"]!.GetValue<string>());
        Assert.Equal("王經理", ra["subjectLabel"]!.GetValue<string>());
        Assert.Empty(ra["leaks"]!.AsArray());
        Assert.NotNull(res.First(x => x!["roleId"]!.GetValue<int>() == b.Id)!["error"]);
        // 阿哲的提示：看不到美玲的人格、交代、內心想法
        var prompt = f.Ai.Prompts.Last(p => p.StartsWith("你是「" + a.Name + "」。你剛參加完", StringComparison.Ordinal));
        foreach (var secret in new[] { BPersona, BBrief, BThought }) Assert.DoesNotContain(secret, prompt);
        Assert.Contains("【這份報告的對象】「王經理」（使用者）", prompt);
        Assert.Contains("【使用者特別想了解】被質疑時的反應", prompt);

        var saved = (await c.GetJson($"/api/stages/{id}/host/reports")).AsArray();
        Assert.Single(saved);
        var md = await c.GetStringAsync($"/api/stages/{id}/host/reports/markdown");
        Assert.Contains("## " + a.Name + " → 王經理\n重點：被質疑時的反應\n\n阿哲的報告", md);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/stages/{id}/host/reports", new { subject = "role:99999" })).StatusCode);

        // 一般用戶端（沒有主持權限）拿不到報告
        var plain = await f.ClientAsync("一般");
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync($"/api/stages/{id}/host/reports")).StatusCode);

        (await c.DeleteAsync($"/api/stages/{id}")).EnsureSuccessStatusCode();
        Assert.Equal(0, await f.DbAsync(db => db.StageReports.CountAsync(x => x.StageId == id)));
        Assert.Equal(0, await f.DbAsync(db => db.PromptLogs.CountAsync(x => x.StageId == id)));
    }
}
