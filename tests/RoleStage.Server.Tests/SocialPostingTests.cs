using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data.Entities;
using RoleStage.Server.Social;

namespace RoleStage.Server.Tests;

/// <summary>
/// 社群平台的發文：排程（時段、上限、草稿堆著不寫、方向輪流、先更新趨勢、自動送出）、送出佇列（核准、認領只給一個分頁、回報、取消、太久沒送改回草稿、
/// 沒回報的當成失敗）、讀到自己的貼文時對上，以及 AI 寫的貼文不拿來學、不當語氣範本。帳號與內容都是虛構的。
/// </summary>
public class SocialPostingTests(TestFactory f) : IClassFixture<TestFactory>
{
    private sealed record Ctx(HttpClient C, int ClientId, Role Role);

    private async Task<Ctx> SetupAsync()
    {
        var name = "Threads 發文" + Guid.NewGuid().ToString("N")[..6];
        var c = await f.ClientAsync(name);
        var cid = await f.DbAsync(db => db.ApiClients.Where(x => x.Name == name).Select(x => x.Id).FirstAsync());
        var role = await f.AddRoleAsync("小明分身" + Guid.NewGuid().ToString("N")[..4], persona: "後端工程師（虛構）", style: "簡短");
        // 自己的帳號對應到分身，已經有一篇自己寫的貼文
        await Ingest(c, "profile", [new { code = "DXown001", author = "xiaoming.demo", text = "今天終於下班了", at = DateTime.UtcNow.AddDays(-1).ToString("o") }],
            new { handle = "xiaoming.demo", name = "王小明", isMe = true });
        await f.DbAsync(async db => { (await db.SocialAccounts.FirstAsync(a => a.ClientId == cid && a.IsMe)).RoleId = role.Id; return await db.SaveChangesAsync(); });
        return new Ctx(c, cid, role);
    }

    private static async Task<JsonNode> Ingest(HttpClient c, string page, object[] posts, object? profile = null)
    {
        var r = await c.PostAsJsonAsync("/api/social/ingest", new { platform = "threads", page, agent = "擴充功能 0.7.0", posts, profile, notices = Array.Empty<object>() });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    private async Task<T> WithSocial<T>(Func<SocialService, RoleStage.Data.RoleStageDb, Task<T>> fn)
    {
        using var scope = f.Services.CreateScope();
        return await fn(scope.ServiceProvider.GetRequiredService<SocialService>(), scope.ServiceProvider.GetRequiredService<RoleStage.Data.RoleStageDb>());
    }

    private Task<(SocialDraft? Draft, string? Skipped)> RunAsync(int cid, Action<SocialSchedule> setup, bool manual = false)
        => WithSocial(async (s, db) =>
        {
            var sc = await s.ScheduleAsync(cid, "threads", default);
            setup(sc);
            await db.SaveChangesAsync();
            return await s.RunScheduleAsync(sc, manual, default);
        });

    private static async Task<JsonNode> Outbox(HttpClient c) => await c.GetJson("/api/social/outbox?platform=threads");

    [Fact]
    public async Task 排程寫成草稿_方向輪流_先更新趨勢_不重複最近寫過的_上限與草稿堆著不寫_時段外不寫()
    {
        var x = await SetupAsync();
        var prompts = new List<string>();
        var n = 0;
        f.Ai.Respond = p =>
        {
            if (p.StartsWith("你是社群觀察助理", StringComparison.Ordinal)) return "話題：天氣變冷";
            if (p.StartsWith("你要扮演下面這個角色", StringComparison.Ordinal)) { lock (prompts) prompts.Add(p); return "第 " + Interlocked.Increment(ref n) + " 篇貼文"; }
            return FakeAi.Silent();
        };
        var (d, skipped) = await RunAsync(x.ClientId, s => { s.Enabled = true; s.Topics = "工作日常\n最近看的書"; s.DailyCap = 5; s.IntervalMinutes = 120; });
        Assert.Null(skipped);
        Assert.Equal((SocialDraftStatus.Draft, "排程", "第 1 篇貼文", x.Role.Id), (d!.Status, d.Note, d.Text, d.RoleId));
        Assert.Contains("【這次的方向】\n工作日常", prompts[0]);
        Assert.Contains("【最近的趨勢整理】\n話題：天氣變冷", prompts[0]); // 沒有趨勢分析：先分析一次
        Assert.Contains("- 今天終於下班了", prompts[0]);
        var sc = await f.DbAsync(db => db.SocialSchedules.FirstAsync(s => s.ClientId == x.ClientId));
        Assert.True(sc.NextAt > DateTime.UtcNow.AddMinutes(100));

        (d, _) = await RunAsync(x.ClientId, _ => { });
        Assert.Contains("【這次的方向】\n最近看的書", prompts[1]);
        Assert.Contains("【最近已經替這個角色寫好、排定或剛發出的貼文】（不要重複這些內容與開頭）\n- 第 1 篇貼文", prompts[1]);
        Assert.Equal(1, await f.DbAsync(db => db.SocialTrends.CountAsync(t => t.ClientId == x.ClientId))); // 一天內不重複分析

        // 草稿堆了 3 篇沒處理：先不寫
        await RunAsync(x.ClientId, _ => { });
        (d, skipped) = await RunAsync(x.ClientId, _ => { });
        Assert.Null(d);
        Assert.Contains("等你決定", skipped);
        // 「現在寫一篇」不看這些限制
        (d, _) = await RunAsync(x.ClientId, _ => { }, manual: true);
        Assert.Equal(("手動", SocialDraftStatus.Draft), (d!.Note, d.Status));
        // 24 小時上限
        await f.DbAsync(db => db.SocialDrafts.Where(z => z.ClientId == x.ClientId && z.Status == SocialDraftStatus.Draft).ExecuteUpdateAsync(u => u.SetProperty(z => z.Status, SocialDraftStatus.Rejected)));
        (d, skipped) = await RunAsync(x.ClientId, s => s.DailyCap = 3);
        Assert.Null(d);
        Assert.Contains("24 小時內已經寫了 3 篇", skipped);
        // 時段外
        var dow = (int)DateTime.Now.AddDays(3).DayOfWeek;
        var other = "日一二三四五六"[dow];
        (d, skipped) = await RunAsync(x.ClientId, s => { s.DailyCap = 50; s.Hours = other + " 00:00-23:59"; });
        Assert.Equal("不在發文時段", skipped);
    }

    [Fact]
    public async Task 核准_認領只給一個分頁_送出_讀到自己的貼文時對上_AI寫的不拿來學也不當範本()
    {
        var x = await SetupAsync();
        string? last = null;
        f.Ai.Respond = p => { if (p.StartsWith("你要扮演下面這個角色", StringComparison.Ordinal)) { last = p; return "冷天就是要爬山 #週末"; } return "話題"; };
        var (d, _) = await RunAsync(x.ClientId, s => s.RefreshTrend = false, manual: true);
        var box = await Outbox(x.C);
        Assert.Equal(d!.Id, box["drafts"]![0]!["id"]!.GetValue<long>());
        Assert.Equal(x.Role.Name, box["drafts"]![0]!["roleName"]!.GetValue<string>());
        Assert.Empty(box["send"]!.AsArray());

        Assert.Equal(HttpStatusCode.NoContent, (await x.C.PostAsJsonAsync($"/api/social/drafts/{d.Id}/approve", new { text = "冷天就是要爬山\n#週末" })).StatusCode);
        box = await Outbox(x.C);
        Assert.Equal("冷天就是要爬山\n#週末", box["send"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NoContent, (await x.C.PostAsync($"/api/social/outbox/{d.Id}/claim", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await x.C.PostAsync($"/api/social/outbox/{d.Id}/claim", null)).StatusCode); // 另一個分頁
        Assert.Empty((await Outbox(x.C))["send"]!.AsArray());
        Assert.Equal(HttpStatusCode.Conflict, (await x.C.PostAsync($"/api/social/outbox/{d.Id}/hold", null)).StatusCode);
        await x.C.PostAsJsonAsync($"/api/social/outbox/{d.Id}/ack", new { ok = true });
        var sent = await f.DbAsync(db => db.SocialDrafts.FirstAsync(z => z.Id == d.Id));
        Assert.Equal(SocialDraftStatus.Sent, sent.Status);
        Assert.NotNull(sent.SentAt);

        // 讀到自己的個人頁：對上那一篇
        await Ingest(x.C, "profile", [new { code = "DXnew001", author = "xiaoming.demo", text = "冷天就是要爬山\n#週末", at = DateTime.UtcNow.ToString("o") }],
            new { handle = "xiaoming.demo", isMe = true });
        Assert.Equal("DXnew001", await f.DbAsync(db => db.SocialDrafts.Where(z => z.Id == d.Id).Select(z => z.PostedCode).FirstAsync()));

        // 之後寫：AI 寫的那篇不當成角色自己的貼文（只出現在「最近已經寫過」）
        await RunAsync(x.ClientId, _ => { }, manual: true);
        Assert.Contains("- 今天終於下班了", last);
        var l = last!;
        var ownPart = l[l.IndexOf("【這個角色最近在", StringComparison.Ordinal)..l.IndexOf("【最近已經替", StringComparison.Ordinal)];
        Assert.DoesNotContain("冷天就是要爬山", ownPart);
        // 從貼文學習也不帶它
        var acc = await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == x.ClientId && a.IsMe).Select(a => a.Id).FirstAsync());
        var text = await WithSocial((s, _) => s.LearnTextAsync(x.ClientId, "threads", [acc], default));
        Assert.Contains("xiaoming.demo：今天終於下班了", text);
        Assert.DoesNotContain("冷天就是要爬山", text);
    }

    [Fact]
    public async Task 自動送出_倒數中取消_太久沒送改回草稿_沒回報的當成失敗_之後對上改成已送出_回覆不能送()
    {
        var x = await SetupAsync();
        f.Ai.Respond = p => p.StartsWith("你要扮演下面這個角色", StringComparison.Ordinal) ? "下雨天喝熱可可" : "話題";
        var (d, _) = await RunAsync(x.ClientId, s => { s.Enabled = true; s.AutoSend = true; s.AutoDelayMinutes = 10; s.RefreshTrend = false; });
        Assert.Equal(SocialDraftStatus.Approved, d!.Status);
        Assert.True(d.SendAfter > DateTime.UtcNow.AddMinutes(9));
        Assert.Equal(HttpStatusCode.Conflict, (await x.C.PostAsync($"/api/social/outbox/{d.Id}/claim", null)).StatusCode); // 還沒到時間
        Assert.Equal(HttpStatusCode.NoContent, (await x.C.PostAsync($"/api/social/outbox/{d.Id}/hold", null)).StatusCode);
        Assert.Equal(d.Id, (await Outbox(x.C))["drafts"]![0]!["id"]!.GetValue<long>());

        // 核准後 3 小時都沒送：改回草稿
        await x.C.PostAsJsonAsync($"/api/social/drafts/{d.Id}/approve", new { });
        await f.DbAsync(db => db.SocialDrafts.Where(z => z.Id == d.Id).ExecuteUpdateAsync(u => u.SetProperty(z => z.SendAfter, DateTime.UtcNow.AddHours(-3))));
        var box = await Outbox(x.C);
        Assert.Empty(box["send"]!.AsArray());
        Assert.Contains("改回草稿", box["drafts"]![0]!["error"]!.GetValue<string>());

        // 開始送之後沒有回報：當成失敗；之後讀到自己的貼文對上了，改成已送出
        await x.C.PostAsJsonAsync($"/api/social/drafts/{d.Id}/approve", new { });
        await x.C.PostAsync($"/api/social/outbox/{d.Id}/claim", null);
        await f.DbAsync(db => db.SocialDrafts.Where(z => z.Id == d.Id).ExecuteUpdateAsync(u => u.SetProperty(z => z.ClaimedAt, DateTime.UtcNow.AddMinutes(-5))));
        await Outbox(x.C);
        var failed = await f.DbAsync(db => db.SocialDrafts.FirstAsync(z => z.Id == d.Id));
        Assert.Equal(SocialDraftStatus.Failed, failed.Status);
        Assert.Contains("確認有沒有發出去", failed.Error);
        await Ingest(x.C, "feed", [new { code = "DXnew777", author = "xiaoming.demo", text = "下雨天喝熱可可", at = DateTime.UtcNow.ToString("o") }]);
        var ok = await f.DbAsync(db => db.SocialDrafts.FirstAsync(z => z.Id == d.Id));
        Assert.Equal((SocialDraftStatus.Sent, "DXnew777", (string?)null), (ok.Status, ok.PostedCode, ok.Error));

        // 預演的回覆不能送；預演的發文可以放進草稿
        await Ingest(x.C, "post", [new { code = "DXother1", author = "lin.chiaying", text = "大家週末去哪？", at = DateTime.UtcNow.ToString("o") }]);
        var reply = await WithSocial((s, _) => s.RehearseAsync(x.ClientId, "threads", x.Role.Id, null, "DXother1", default));
        var bad = await x.C.PostAsJsonAsync($"/api/social/drafts/{reply.Id}/approve", new { });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var preview = await WithSocial((s, _) => s.RehearseAsync(x.ClientId, "threads", x.Role.Id, "天氣", null, default));
        await WithSocial(async (s, _) => { await s.ToDraftAsync(x.ClientId, preview.Id, default); return 0; });
        Assert.Contains((await Outbox(x.C))["drafts"]!.AsArray(), i => i!["id"]!.GetValue<long>() == preview.Id && i["note"]!.GetValue<string>() == "預演改成草稿");
        // 別的用戶端碰不到
        var y = await f.ClientAsync("別人" + Guid.NewGuid().ToString("N")[..4]);
        Assert.Equal(HttpStatusCode.NotFound, (await y.PostAsJsonAsync($"/api/social/drafts/{preview.Id}/approve", new { })).StatusCode);
    }

    [Fact]
    public async Task 發文分頁_排程設定_現在寫一篇_核准()
    {
        var x = await SetupAsync();
        f.Ai.Respond = p => p.StartsWith("你要扮演下面這個角色", StringComparison.Ordinal) ? "分頁寫的貼文" : "話題";
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var url = "/platforms/threads?clientId=" + x.ClientId + "&tab=compose";
        var page = await b.GetStringAsync(url);
        Assert.Contains("排程發文", page);
        Assert.Contains("目前會用：" + x.Role.Name, page);

        var r = await Html.PostFormAsync(b, url, "/platforms/threads?handler=schedule", new Dictionary<string, string>
            { ["clientId"] = x.ClientId.ToString(), ["enabled"] = "true", ["intervalHours"] = "6", ["dailyCap"] = "2", ["hours"] = "隨便寫", ["autoDelayMinutes"] = "5" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.False(await f.DbAsync(db => db.SocialSchedules.AnyAsync(s => s.ClientId == x.ClientId && s.Enabled)));
        await Html.PostFormAsync(b, url, "/platforms/threads?handler=schedule", new Dictionary<string, string>
            { ["clientId"] = x.ClientId.ToString(), ["enabled"] = "true", ["intervalHours"] = "6", ["dailyCap"] = "2", ["hours"] = "08:00-23:00", ["topics"] = "工作\n\n 書 ", ["autoDelayMinutes"] = "5" });
        var sc = await f.DbAsync(db => db.SocialSchedules.FirstAsync(s => s.ClientId == x.ClientId));
        Assert.Equal((true, 360, 2, "工作\n書", false, false), (sc.Enabled, sc.IntervalMinutes, sc.DailyCap, sc.Topics, sc.AutoSend, sc.RefreshTrend));
        Assert.NotNull(sc.NextAt);

        await Html.PostFormAsync(b, url, "/platforms/threads?handler=writenow", new Dictionary<string, string> { ["clientId"] = x.ClientId.ToString() });
        var d = await f.DbAsync(db => db.SocialDrafts.FirstAsync(z => z.ClientId == x.ClientId && z.Status == SocialDraftStatus.Draft));
        Assert.Contains("分頁寫的貼文", await b.GetStringAsync(url));
        await Html.PostFormAsync(b, url, "/platforms/threads?handler=post", new Dictionary<string, string>
            { ["clientId"] = x.ClientId.ToString(), ["id"] = d.Id.ToString(), ["act"] = "approve", ["text"] = "改過的貼文" });
        Assert.Equal(("改過的貼文", SocialDraftStatus.Approved), await f.DbAsync(db => db.SocialDrafts.Where(z => z.Id == d.Id).Select(z => ValueTuple.Create(z.Text, z.Status)).FirstAsync()));
        Assert.Contains("排定送出（1）", await b.GetStringAsync(url));

        // 用量頁：今天的 AI 呼叫依用途、來源列出，以及資料量
        var usage = await b.GetStringAsync("/platforms/usage?days=1");
        Assert.Contains("社群：預演與寫貼文", usage);
        Assert.Contains("Threads 貼文與留言", usage);
        Assert.Contains("href=\"/platforms/usage\"", await b.GetStringAsync("/platforms"));
    }
}
