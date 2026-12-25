using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>
/// 社群平台（Threads）：擴充功能送來的貼文、個人頁、動態；追蹤與「這是我」；管理頁；趨勢分析、預演、從貼文學習；
/// 用戶端之間隔離、刪除用戶端或角色時一起刪。帳號與內容都是虛構的。
/// </summary>
public class SocialTests(TestFactory f) : IClassFixture<TestFactory>
{
    private sealed record Ctx(HttpClient C, int ClientId);

    private async Task<Ctx> SetupAsync()
    {
        var name = "Threads 擴充功能" + Guid.NewGuid().ToString("N")[..6];
        var c = await f.ClientAsync(name);
        var cid = await f.DbAsync(db => db.ApiClients.Where(x => x.Name == name).Select(x => x.Id).FirstAsync());
        return new Ctx(c, cid);
    }

    private static string T(int hoursAgo) => DateTime.UtcNow.AddHours(-hoursAgo).ToString("o");

    private static object P(string code, string author, string text, int hoursAgo = 1, string? thread = null, string? stats = null)
        => new { code, author, text, at = T(hoursAgo), thread, stats, media = 0 };

    private static async Task<JsonNode> Ingest(HttpClient c, string page, object[] posts, object? profile = null, object[]? notices = null)
    {
        var r = await c.PostAsJsonAsync("/api/social/ingest", new { platform = "threads", page, agent = "擴充功能 0.7.0", posts, profile, notices = notices ?? [] });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    [Fact]
    public async Task 收貼文_去重_留言記串文_截斷的內容不蓋掉完整的_個人頁認出自己_動態()
    {
        var x = await SetupAsync();
        var r = await Ingest(x.C, "post", [
            P("DXmain01", "lin.chiaying", "今天試了新開的咖啡店\n手沖很穩", 5, stats: "讚 12・回覆 2"),
            P("DXrep001", "chen.mingde", "我都在家睡覺", 4, thread: "DXmain01"),
        ]);
        Assert.Equal((2, 2), (r["posts"]!.GetValue<int>(), r["newPosts"]!.GetValue<int>()));
        Assert.Equal(RoleStage.Server.Relay.RelayService.AgentVersion, r["agentVersion"]!.GetValue<string>());
        // 重送：不重複；列表上只顯示開頭的話不蓋掉完整內容
        r = await Ingest(x.C, "feed", [P("DXmain01", "lin.chiaying", "今天試了新開的咖啡店…", 5), new { code = "bad/code", author = "x", text = "不合格的代號" }]);
        Assert.Equal((1, 0), (r["posts"]!.GetValue<int>(), r["newPosts"]!.GetValue<int>()));
        var main = await f.DbAsync(db => db.SocialPosts.SingleAsync(p => p.ClientId == x.ClientId && p.Code == "DXmain01"));
        Assert.Equal(("今天試了新開的咖啡店\n手沖很穩", "讚 12・回覆 2", "post"), (main.Text, main.Stats, main.Source));
        Assert.Null(main.ThreadCode);
        Assert.Equal("DXmain01", await f.DbAsync(db => db.SocialPosts.Where(p => p.ClientId == x.ClientId && p.Code == "DXrep001").Select(p => p.ThreadCode).FirstAsync()));
        Assert.Equal(2, await f.DbAsync(db => db.SocialAccounts.CountAsync(a => a.ClientId == x.ClientId)));

        // 自己的個人頁：認出是我（只會有一個）
        r = await Ingest(x.C, "profile", [P("DXmine01", "xiaoming.demo", "報表做完了", 2)],
            new { handle = "xiaoming.demo", name = "王小明", bio = "後端工程師（虛構）", followers = "12 位粉絲", isMe = true });
        Assert.True(r["account"]!["isMe"]!.GetValue<bool>());
        Assert.Equal(1, r["account"]!["posts"]!.GetValue<int>());
        Assert.Equal("xiaoming.demo", r["tracked"]![0]!["handle"]!.GetValue<string>());
        await Ingest(x.C, "profile", [], new { handle = "lin.chiaying", name = "林佳穎", bio = "", followers = "1,234 位粉絲", isMe = false });
        var me = await f.DbAsync(db => db.SocialAccounts.SingleAsync(a => a.ClientId == x.ClientId && a.IsMe));
        Assert.Equal(("xiaoming.demo", "王小明", "12 位粉絲"), (me.Handle, me.DisplayName, me.Followers));

        // 動態：去重；回覆你的那則也存成貼文
        object[] notices = [new { actor = "chen.mingde", text = "回覆了你的串文\n這個報表我也想要一份", post = "DXact001", at = T(1), section = "今天" },
            new { actor = "wang.yuting", text = "已追蹤你", post = "", at = T(2), section = "今天" }];
        r = await Ingest(x.C, "activity", [P("DXact001", "chen.mingde", "這個報表我也想要一份", 1)], notices: notices);
        Assert.Equal(2, r["notices"]!.GetValue<int>());
        Assert.Equal(0, (await Ingest(x.C, "activity", [], notices: notices))["notices"]!.GetValue<int>());
        Assert.Equal("activity", await f.DbAsync(db => db.SocialPosts.Where(p => p.ClientId == x.ClientId && p.Code == "DXact001").Select(p => p.Source).FirstAsync()));

        // 別的用戶端看不到；不是社群平台的代號被拒絕
        var y = await SetupAsync();
        await Ingest(y.C, "feed", [P("DXmain01", "lin.chiaying", "別人的同一篇", 5)]);
        Assert.Equal("今天試了新開的咖啡店\n手沖很穩", await f.DbAsync(db => db.SocialPosts.Where(p => p.ClientId == x.ClientId && p.Code == "DXmain01").Select(p => p.Text).FirstAsync()));
        var bad = await x.C.PostAsJsonAsync("/api/social/ingest", new { platform = "teamplus", page = "feed", posts = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("bad_platform", (await bad.Content.ReadFromJsonAsync<JsonNode>())!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task 面板追蹤帳號與標成自己()
    {
        var x = await SetupAsync();
        await Ingest(x.C, "profile", [P("DXp00001", "huang.zhiwei", "開箱", 3)], new { handle = "huang.zhiwei", name = "黃志偉" });
        var s = await x.C.PostJson("/api/social/account", new { platform = "threads", handle = "@huang.zhiwei", tracked = true });
        Assert.True(s["tracked"]!.GetValue<bool>());
        var r = await Ingest(x.C, "feed", []);
        Assert.Equal(["huang.zhiwei"], r["tracked"]!.AsArray().Select(t => t!["handle"]!.GetValue<string>()));
        await x.C.PostJson("/api/social/account", new { platform = "threads", handle = "lin.chiaying", isMe = true });
        await x.C.PostJson("/api/social/account", new { platform = "threads", handle = "xiaoming.demo", isMe = true });
        Assert.Equal(["xiaoming.demo"], await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == x.ClientId && a.IsMe).Select(a => a.Handle).ToListAsync()));
        var bad = await x.C.PostAsJsonAsync("/api/social/account", new { platform = "threads", handle = "不合格 帳號", tracked = true });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task 管理頁_帳號設定_趨勢分析_預演發文與回覆_刪除角色連預演一起刪()
    {
        var x = await SetupAsync();
        var role = await f.AddRoleAsync("小明分身" + Guid.NewGuid().ToString("N")[..4], persona: "後端工程師，喜歡爬山（虛構）", style: "簡短、偶爾用表情符號");
        await f.DbAsync(async db => { db.RolePlatformHabits.Add(new RolePlatformHabit { RoleId = role.Id, Platform = "threads", Text = "發文常用 #週末", UpdatedAt = DateTime.UtcNow }); return await db.SaveChangesAsync(); });
        await Ingest(x.C, "post", [
            P("DXtr0001", "lin.chiaying", "下雨天就是要喝熱的", 10, stats: "讚 88"),
            P("DXtr0002", "chen.mingde", "我也覺得", 9, thread: "DXtr0001"),
            P("DXtr0003", "xiaoming.demo", "週末去爬山 #週末", 30),
        ]);
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var url = "/platforms/threads?clientId=" + x.ClientId;
        Assert.Contains("追蹤的帳號還沒有貼文", await b.GetStringAsync(url));
        Assert.Contains("下雨天就是要喝熱的", await b.GetStringAsync(url + "&who=all"));
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync("/platforms/telegram")).StatusCode);

        // 帳號分頁：追蹤、對應角色、標籤；自己的帳號對應到分身
        var lin = await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == x.ClientId && a.HandleNorm == "lin.chiaying").Select(a => a.Id).FirstAsync());
        var mine = await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == x.ClientId && a.HandleNorm == "xiaoming.demo").Select(a => a.Id).FirstAsync());
        var r = await Html.PostFormAsync(b, url + "&tab=accounts", "/platforms/threads?handler=account", new Dictionary<string, string>
            { ["clientId"] = x.ClientId.ToString(), ["id"] = lin.ToString(), ["tracked"] = "true", ["tagText"] = "朋友、咖啡,朋友" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        await Html.PostFormAsync(b, url + "&tab=accounts", "/platforms/threads?handler=account", new Dictionary<string, string>
            { ["clientId"] = x.ClientId.ToString(), ["id"] = mine.ToString(), ["isMe"] = "true", ["roleId"] = role.Id.ToString() });
        var acc = await f.DbAsync(db => db.SocialAccounts.FirstAsync(a => a.Id == lin));
        Assert.Equal((true, "朋友\n咖啡"), (acc.Tracked, acc.Tags));
        var accounts = await b.GetStringAsync(url + "&tab=accounts");
        Assert.Contains("data-lt-tag=\"咖啡\"", accounts);
        Assert.Contains("你的帳號：@xiaoming.demo（對應到角色「" + role.Name + "」）", accounts);
        Assert.Contains("下雨天就是要喝熱的", await b.GetStringAsync(url));

        // 趨勢分析：讀追蹤的帳號
        string? trendPrompt = null, rehearsePrompt = null;
        f.Ai.Respond = p =>
        {
            if (p.StartsWith("你是社群觀察助理", StringComparison.Ordinal)) { trendPrompt = p; return "話題：天氣變冷、熱飲"; }
            if (p.StartsWith("你要扮演下面這個角色", StringComparison.Ordinal)) { rehearsePrompt = p; return "「冷天就是要爬山取暖 #週末」"; }
            return FakeAi.Silent();
        };
        r = await Html.PostFormAsync(b, url + "&tab=trend", "/platforms/threads?handler=trend", new Dictionary<string, string> { ["clientId"] = x.ClientId.ToString(), ["days"] = "7" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.NotNull(trendPrompt);
        Assert.Contains("@lin.chiaying（", trendPrompt);
        Assert.Contains("讚 88）：下雨天就是要喝熱的", trendPrompt);
        Assert.DoesNotContain("我也覺得", trendPrompt); // chen.mingde 沒有追蹤
        var trend = await f.DbAsync(db => db.SocialTrends.SingleAsync(t => t.ClientId == x.ClientId));
        Assert.Equal("話題：天氣變冷、熱飲", trend.Text);
        Assert.Equal(PromptPurpose.Trend, await f.DbAsync(db => db.PromptLogs.Where(l => l.Id == trend.LogId).Select(l => l.Purpose).FirstAsync()));

        // 預演發文：角色設定 + Threads 的習慣 + 自己最近的貼文 + 趨勢；只存起來
        await Html.PostFormAsync(b, url + "&tab=trend", "/platforms/threads?handler=rehearse", new Dictionary<string, string>
            { ["clientId"] = x.ClientId.ToString(), ["roleId"] = role.Id.ToString(), ["topic"] = "天氣" });
        Assert.NotNull(rehearsePrompt);
        Assert.Contains("名字：" + role.Name + "\n", rehearsePrompt);
        Assert.Contains("簡短、偶爾用表情符號\n在 Threads 上：發文常用 #週末", rehearsePrompt);
        Assert.Contains("- 週末去爬山 #週末", rehearsePrompt);
        Assert.Contains("【最近的趨勢整理】\n話題：天氣變冷、熱飲", rehearsePrompt);
        Assert.Contains("【這次的方向】\n天氣", rehearsePrompt);
        var d = await f.DbAsync(db => db.SocialDrafts.SingleAsync(z => z.ClientId == x.ClientId));
        Assert.Equal(("冷天就是要爬山取暖 #週末", (string?)null, SocialDraftStatus.Preview), (d.Text, d.ReplyToCode, d.Status));
        var page = await b.GetStringAsync(url + "&tab=trend");
        Assert.Contains("冷天就是要爬山取暖 #週末", page);
        Assert.Contains("話題：天氣變冷、熱飲", page);

        // 預演回覆：帶要回覆的貼文與底下的留言
        Assert.Contains("要回覆的貼文：", await b.GetStringAsync(url + "&tab=trend&replyTo=DXtr0001"));
        await Html.PostFormAsync(b, url + "&tab=trend&replyTo=DXtr0001", "/platforms/threads?handler=rehearse", new Dictionary<string, string>
            { ["clientId"] = x.ClientId.ToString(), ["roleId"] = role.Id.ToString(), ["replyTo"] = "DXtr0001" });
        Assert.Contains("【要回覆的貼文】\n@lin.chiaying（", rehearsePrompt);
        Assert.Contains("【這篇底下已經有的留言】\n@chen.mingde（", rehearsePrompt);
        Assert.DoesNotContain("【最近的趨勢整理】", rehearsePrompt);
        Assert.Equal(2, await f.DbAsync(db => db.SocialDrafts.CountAsync(z => z.ClientId == x.ClientId)));
        Assert.Equal(2, await f.DbAsync(db => db.PromptLogs.CountAsync(l => l.RoleId == role.Id && l.Purpose == PromptPurpose.Rehearse)));

        // 平台總覽：Threads 的卡片連到管理頁
        var hub = await b.GetStringAsync("/platforms");
        Assert.Contains("href=\"/platforms/threads\"", hub);
        Assert.Contains("追蹤的帳號", hub);

        // 刪除角色：預演與它的送出紀錄一起刪，帳號的對應清掉
        await f.DbAsync(async db => { db.Roles.Remove(await db.Roles.FirstAsync(z => z.Id == role.Id)); return await db.SaveChangesAsync(); });
        Assert.Equal(0, await f.DbAsync(db => db.SocialDrafts.CountAsync(z => z.ClientId == x.ClientId)));
        Assert.Null(await f.DbAsync(db => db.SocialAccounts.Where(a => a.Id == mine).Select(a => a.RoleId).FirstAsync()));
    }

    [Fact]
    public async Task 從貼文學習_整理成對話紀錄_對應的角色加上帳號別名()
    {
        var x = await SetupAsync();
        var role = await f.AddRoleAsync("林佳穎" + Guid.NewGuid().ToString("N")[..4], persona: "上班族（虛構）");
        await Ingest(x.C, "post", [
            P("DXln0001", "lin.chiaying", "今天試了新開的咖啡店", 5),
            P("DXln0002", "chen.mingde", "哪一家？", 4, thread: "DXln0001"),
            P("DXln0003", "lin.chiaying", "巷口那家", 3, thread: "DXln0001"),
        ], new { handle = "lin.chiaying", name = "林佳穎", bio = "喜歡咖啡" });
        var acc = await f.DbAsync(async db => { var a = await db.SocialAccounts.FirstAsync(z => z.ClientId == x.ClientId && z.HandleNorm == "lin.chiaying"); a.RoleId = role.Id; a.Tracked = true; await db.SaveChangesAsync(); return a.Id; });
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var url = "/platforms/threads?clientId=" + x.ClientId + "&tab=learn";
        Assert.Contains("@lin.chiaying", await b.GetStringAsync(url));
        var r = await Html.PostFormAsync(b, url, "/platforms/threads?handler=learn", new Dictionary<string, string> { ["clientId"] = x.ClientId.ToString(), ["ids"] = acc.ToString() });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var to = r.Headers.Location!.OriginalString;
        Assert.StartsWith("/roles/convert?pending=", to);
        var text = (await ScenarioImportTests.BootAsync(b, to))["text"]!.GetValue<string>();
        Assert.Contains("【Threads @lin.chiaying 的貼文（林佳穎）】\n（個人簡介：喜歡咖啡）\nlin.chiaying：今天試了新開的咖啡店\nchen.mingde：哪一家？\n", text);
        Assert.Contains("chen.mingde：哪一家？\nlin.chiaying：巷口那家\n", text);
        Assert.Contains("lin.chiaying", await f.DbAsync(db => db.Roles.Where(z => z.Id == role.Id).Select(z => z.Aliases).FirstAsync()));

        // 沒有貼文的帳號：提示
        await x.C.PostJson("/api/social/account", new { platform = "threads", handle = "nobody.here", tracked = true });
        var empty = await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == x.ClientId && a.HandleNorm == "nobody.here").Select(a => a.Id).FirstAsync());
        r = await Html.PostFormAsync(b, url, "/platforms/threads?handler=learn", new Dictionary<string, string> { ["clientId"] = x.ClientId.ToString(), ["ids"] = empty.ToString() });
        Assert.EndsWith("tab=learn", r.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task 刪除用戶端_社群資料一起刪()
    {
        var x = await SetupAsync();
        await Ingest(x.C, "activity", [P("DXdel001", "chen.mingde", "要刪掉的", 1)], notices: [new { actor = "chen.mingde", text = "回覆了你", post = "DXdel001", at = T(1) }]);
        await f.DbAsync(async db => { db.ApiClients.Remove(await db.ApiClients.FirstAsync(c => c.Id == x.ClientId)); return await db.SaveChangesAsync(); });
        Assert.Equal(0, await f.DbAsync(db => db.SocialPosts.CountAsync(p => p.ClientId == x.ClientId)));
        Assert.Equal(0, await f.DbAsync(db => db.SocialNotices.CountAsync(p => p.ClientId == x.ClientId)));
        Assert.Equal(0, await f.DbAsync(db => db.SocialAccounts.CountAsync(p => p.ClientId == x.ClientId)));
    }
}
