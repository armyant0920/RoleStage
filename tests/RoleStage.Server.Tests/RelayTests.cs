using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>
/// 代答（擴充功能 ↔ RoleStage）：對話列表、讀訊息（第一次只當背景、去重、對到自己送出的）、
/// 規則（只記錄、草稿、自動、關鍵字、只在被 @ 時、暫停）、待送與草稿、每小時上限、用戶端之間隔離。內容都是虛構的。
/// </summary>
public class RelayTests(TestFactory f) : IClassFixture<TestFactory>
{
    private sealed record Ctx(HttpClient C, int ClientId, Role Me);

    private async Task<Ctx> SetupAsync()
    {
        var me = await f.AddRoleAsync("分身" + Guid.NewGuid().ToString("N")[..4], persona: "我自己：後端工程師，說話簡短");
        var c = await f.ClientAsync("Team+ 擴充功能" + Guid.NewGuid().ToString("N")[..4]);
        var snap = await Snapshot(c, []);
        var cid = await f.DbAsync(db => db.ApiClients.Where(x => x.KeyHint != null).OrderByDescending(x => x.Id).Select(x => x.Id).FirstAsync());
        await f.DbAsync(async db => { var p = await db.RelayProfiles.FirstAsync(x => x.ClientId == cid); p.RoleId = me.Id; p.MeName = "王小明"; p.AutoDelaySeconds = 0; return await db.SaveChangesAsync(); });
        return new Ctx(c, cid, me);
    }

    private static async Task<JsonNode> Snapshot(HttpClient c, object[] chats)
    {
        var r = await c.PostAsJsonAsync("/api/relay/snapshot", new { platform = "teamplus", me = "王小明", agent = "測試", chats });
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    private static object Chat(string key, string name, bool group, string preview, string time = "下午 01:00", int unread = 1)
        => new { key, name, isGroup = group, preview, time, unread };

    private static async Task<JsonNode> Read(HttpClient c, string key, string name, bool group, string preview, string time, params object[] messages)
    {
        var r = await c.PostAsJsonAsync("/api/relay/messages", new { platform = "teamplus", key, name, isGroup = group, preview, time, messages });
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    private static object M(string sender, string text, string time = "下午 01:00", bool mine = false, string date = "2026-12-23")
        => new { date, time, sender, text, mine };

    private Task SetAsync(int clientId, string key, Action<RelayConversation> change)
        => f.DbAsync(async db => { var x = await db.RelayConversations.FirstAsync(y => y.ClientId == clientId && y.Key == key); change(x); return await db.SaveChangesAsync(); });

    private async Task<int> StageOf(int clientId, string key)
    {
        var id = await f.DbAsync(db => db.RelayConversations.Where(x => x.ClientId == clientId && x.Key == key).Select(x => x.StageId).FirstAsync());
        await f.DbAsync(async db => { (await db.Stages.FirstAsync(s => s.Id == id)).QuietSeconds = 0; return await db.SaveChangesAsync(); });
        return id!.Value;
    }

    [Fact]
    public async Task 列表預設只記錄_自動模式的對話有變動才要讀_第一次讀只當背景()
    {
        var x = await SetupAsync();
        var asked = 0;
        f.Ai.Respond = p => { if (FakeAi.For(p, x.Me.Name)) Interlocked.Increment(ref asked); return FakeAi.Silent(); };
        var snap = await Snapshot(x.C, [Chat("1001", "李大華", false, "明天開會嗎"), Chat("g-01", "專案群組", true, "陳美玲：好")]);
        Assert.Empty(snap["read"]!.AsArray());
        Assert.Equal(2, await f.DbAsync(db => db.RelayConversations.CountAsync(c => c.ClientId == x.ClientId)));
        Assert.Equal(0, await f.DbAsync(db => db.RelayConversations.CountAsync(c => c.ClientId == x.ClientId && c.StageId != null)));

        await SetAsync(x.ClientId, "1001", c => c.Mode = RelayMode.Auto);
        snap = await Snapshot(x.C, [Chat("1001", "李大華", false, "明天開會嗎"), Chat("g-01", "專案群組", true, "陳美玲：好")]);
        Assert.Equal(["1001"], snap["read"]!.AsArray().Select(k => k!.GetValue<string>()));

        // 第一次讀：舊訊息只當背景，不回覆
        var r = await Read(x.C, "1001", "李大華", false, "明天開會嗎", "下午 01:00",
            M("李大華", "早安", "上午 09:00"), M("", "早", "上午 09:01", mine: true), M("李大華", "明天開會嗎"));
        Assert.True(r["history"]!.GetValue<bool>());
        Assert.Equal(3, r["added"]!.GetValue<int>());
        var sid = await StageOf(x.ClientId, "1001");
        await f.IdleAsync(sid);
        Assert.Equal(0, asked);
        var s = await f.DbAsync(db => db.Stages.Include(y => y.Roles).FirstAsync(y => y.Id == sid));
        Assert.Equal((StageChannel.Relay, x.Me.Id), (s.Channel, s.Roles.Single().RoleId));
        // 自己打的那句記成分身說的、不會再送出
        var mine = await f.DbAsync(db => db.StageMessages.SingleAsync(m => m.StageId == sid && m.Kind == MessageKind.Role));
        Assert.Equal(("早", OutboundState.None), (mine.Text, mine.OutboundState));
        // 列表沒變：不用再讀；重送同樣的訊息不會重複
        Assert.Empty((await Snapshot(x.C, [Chat("1001", "李大華", false, "明天開會嗎")]))["read"]!.AsArray());
        Assert.Equal(0, (await Read(x.C, "1001", "李大華", false, "明天開會嗎", "下午 01:00", M("李大華", "早安", "上午 09:00"), M("李大華", "明天開會嗎")))["added"]!.GetValue<int>());
    }

    [Fact]
    public async Task 自動模式_新訊息由分身回覆_取回送出回報_畫面上出現時對到同一則()
    {
        var x = await SetupAsync();
        f.Ai.Respond = p => FakeAi.For(p, x.Me.Name) ? FakeAi.Reply(["明天十點，會議室 A"], urgency: 8) : FakeAi.Silent();
        await Snapshot(x.C, [Chat("1002", "張志成", false, "在嗎")]);
        await SetAsync(x.ClientId, "1002", c => c.Mode = RelayMode.Auto);
        await Read(x.C, "1002", "張志成", false, "在嗎", "下午 02:00", M("張志成", "在嗎", "下午 02:00"));
        var sid = await StageOf(x.ClientId, "1002");

        await Read(x.C, "1002", "張志成", false, "明天幾點開會？", "下午 02:01", M("張志成", "在嗎", "下午 02:00"), M("張志成", "明天幾點開會？", "下午 02:01"));
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["send"]!.AsArray().Count == 1, what: "待送的回覆");
        var item = (await x.C.GetJson("/api/relay/outbox"))["send"]![0]!;
        Assert.Equal(("1002", "張志成", "明天十點，會議室 A"), (item["key"]!.GetValue<string>(), item["name"]!.GetValue<string>(), item["text"]!.GetValue<string>()));
        var id = item["id"]!.GetValue<long>();
        Assert.Equal(HttpStatusCode.NoContent, (await x.C.PostAsJsonAsync($"/api/relay/outbox/{id}/ack", new { ok = true })).StatusCode);
        Assert.Empty((await x.C.GetJson("/api/relay/outbox"))["send"]!.AsArray());

        // 送出的回覆出現在畫面上：對到同一則，不重複記
        var r = await Read(x.C, "1002", "張志成", false, "明天十點，會議室 A", "下午 02:02",
            M("張志成", "明天幾點開會？", "下午 02:01"), M("", "明天十點，會議室 A", "下午 02:02", mine: true));
        Assert.Equal((0, 1), (r["added"]!.GetValue<int>(), r["matched"]!.GetValue<int>()));
        Assert.Equal(1, await f.DbAsync(db => db.StageMessages.CountAsync(m => m.StageId == sid && m.Kind == MessageKind.Role)));
        Assert.StartsWith("rl-", await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == sid && m.Kind == MessageKind.Role).Select(m => m.ExternalId!).FirstAsync()));

        // 送出失敗：記下原因，主持人看得到
        await Read(x.C, "1002", "張志成", false, "還有別的事嗎", "下午 02:05", M("張志成", "還有別的事嗎", "下午 02:05"));
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["send"]!.AsArray().Count == 1, what: "第二則待送");
        var id2 = (await x.C.GetJson("/api/relay/outbox"))["send"]![0]!["id"]!.GetValue<long>();
        await x.C.PostAsJsonAsync($"/api/relay/outbox/{id2}/ack", new { ok = false, error = "找不到輸入框" });
        Assert.True(await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.StageId == sid && m.HostOnly && m.Text.Contains("找不到輸入框"))));

        // 別的用戶端碰不到
        var other = await f.ClientAsync("別人的擴充功能");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/relay/outbox/{id}/ack", new { ok = true })).StatusCode);
    }

    [Fact]
    public async Task 草稿模式_核准可以改內容_不要就刪掉_倒數中取消會變草稿()
    {
        var x = await SetupAsync();
        var n = 0;
        f.Ai.Respond = p => FakeAi.For(p, x.Me.Name) ? FakeAi.Reply(["草稿" + Interlocked.Increment(ref n)], urgency: 8) : FakeAi.Silent();
        await Snapshot(x.C, [Chat("1003", "林雅婷", false, "嗨")]);
        await SetAsync(x.ClientId, "1003", c => c.Mode = RelayMode.Draft);
        await Read(x.C, "1003", "林雅婷", false, "嗨", "上午 10:00", M("林雅婷", "嗨", "上午 10:00"));
        var sid = await StageOf(x.ClientId, "1003");

        await Read(x.C, "1003", "林雅婷", false, "報表好了嗎", "上午 10:01", M("林雅婷", "報表好了嗎", "上午 10:01"));
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["drafts"]!.AsArray().Count == 1, what: "草稿");
        var box = await x.C.GetJson("/api/relay/outbox");
        Assert.Empty(box["send"]!.AsArray());
        var d = box["drafts"]![0]!["id"]!.GetValue<long>();
        (await x.C.PostAsJsonAsync($"/api/relay/drafts/{d}/approve", new { text = "下午給你" })).EnsureSuccessStatusCode();
        var send = (await x.C.GetJson("/api/relay/outbox"))["send"]!.AsArray();
        Assert.Equal("下午給你", send.Single()!["text"]!.GetValue<string>());
        await x.C.PostAsJsonAsync($"/api/relay/drafts/{d}/approve", new { text = "x" }).ContinueWith(t => Assert.Equal(HttpStatusCode.Conflict, t.Result.StatusCode));

        await Read(x.C, "1003", "林雅婷", false, "那數字呢", "上午 10:05", M("林雅婷", "那數字呢", "上午 10:05"));
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["drafts"]!.AsArray().Count == 1, what: "第二則草稿");
        var d2 = (await x.C.GetJson("/api/relay/outbox"))["drafts"]![0]!["id"]!.GetValue<long>();
        (await x.C.PostAsync($"/api/relay/drafts/{d2}/reject", null)).EnsureSuccessStatusCode();
        Assert.False(await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.Id == d2)));

        // 自動模式倒數中取消：改成草稿
        await SetAsync(x.ClientId, "1003", c => c.Mode = RelayMode.Auto);
        await f.DbAsync(async db => { (await db.RelayProfiles.FirstAsync(p => p.ClientId == x.ClientId)).AutoDelaySeconds = 60; return await db.SaveChangesAsync(); });
        await Read(x.C, "1003", "林雅婷", false, "收到嗎", "上午 10:09", M("林雅婷", "收到嗎", "上午 10:09"));
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["send"]!.AsArray().Any(i => i!["text"]!.GetValue<string>().StartsWith("草稿")), what: "倒數中的回覆");
        var pending = (await x.C.GetJson("/api/relay/outbox"))["send"]!.AsArray().First(i => i!["text"]!.GetValue<string>().StartsWith("草稿"))!;
        Assert.True(pending["sendAfter"]!.GetValue<DateTime>() > DateTime.UtcNow.AddSeconds(30));
        (await x.C.PostAsync($"/api/relay/outbox/{pending["id"]!.GetValue<long>()}/hold", null)).EnsureSuccessStatusCode();
        var drafts = (await x.C.GetJson("/api/relay/outbox"))["drafts"]!.AsArray();
        Assert.Contains(drafts, i => i!["note"]!.GetValue<string>() == "已取消自動送出");
    }

    [Fact]
    public async Task 規則_關鍵字_群組只在被提到時_暫停_每小時上限()
    {
        var x = await SetupAsync();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        f.Ai.Respond = p =>
        {
            if (!FakeAi.For(p, x.Me.Name)) return FakeAi.Silent();
            asked.Enqueue(p);
            return FakeAi.Reply(["收到"], urgency: 8);
        };
        await Snapshot(x.C, [Chat("g-02", "週會群組", true, "陳美玲：大家好")]);
        await SetAsync(x.ClientId, "g-02", c => { c.Mode = RelayMode.Auto; c.MentionOnly = true; c.Exclude = "薪水"; });
        await Read(x.C, "g-02", "週會群組", true, "陳美玲：大家好", "上午 09:00", M("陳美玲", "大家好", "上午 09:00"));
        var sid = await StageOf(x.ClientId, "g-02");

        // 沒有 @ 我：不回
        await Read(x.C, "g-02", "週會群組", true, "陳美玲：今天誰值班", "上午 09:01", M("陳美玲", "今天誰值班", "上午 09:01"));
        await f.IdleAsync(sid);
        Assert.Empty(asked);
        // @ 我但含排除的字：不回
        await Read(x.C, "g-02", "週會群組", true, "陳美玲：@王小明 薪水", "上午 09:02", M("陳美玲", "@王小明 薪水單收到了嗎", "上午 09:02"));
        await f.IdleAsync(sid);
        Assert.Empty(asked);
        // @ 我：回
        await Read(x.C, "g-02", "週會群組", true, "陳美玲：@王小明 你看一下", "上午 09:03", M("陳美玲", "@王小明 你看一下這個", "上午 09:03"));
        await TestFactory.Until(() => Task.FromResult(!asked.IsEmpty), what: "被 @ 時回覆");
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["send"]!.AsArray().Count == 1, what: "排好的自動回覆");

        // 暫停：不回
        await f.DbAsync(async db => { (await db.RelayProfiles.FirstAsync(p => p.ClientId == x.ClientId)).Paused = true; return await db.SaveChangesAsync(); });
        var before = asked.Count;
        await Read(x.C, "g-02", "週會群組", true, "陳美玲：@王小明 再看一次", "上午 09:05", M("陳美玲", "@王小明 再看一次", "上午 09:05"));
        await f.IdleAsync(sid);
        Assert.Equal(before, asked.Count);
        Assert.True((await Snapshot(x.C, []))["paused"]!.GetValue<bool>());
        // 暫停前排好的自動回覆改成草稿
        var box = await x.C.GetJson("/api/relay/outbox");
        Assert.Empty(box["send"]!.AsArray());
        Assert.Contains(box["drafts"]!.AsArray(), d => d!["note"]!.GetValue<string>().Contains("暫停"));

        // 每小時上限：超過的改成草稿
        await f.DbAsync(async db => { var p = await db.RelayProfiles.FirstAsync(y => y.ClientId == x.ClientId); p.Paused = false; p.HourlyCap = 0; return await db.SaveChangesAsync(); });
        await Read(x.C, "g-02", "週會群組", true, "陳美玲：@王小明 最後一次", "上午 09:09", M("陳美玲", "@王小明 最後一次", "上午 09:09"));
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["drafts"]!.AsArray().Any(d => d!["note"]!.GetValue<string>().Contains("上限")), what: "超過上限改成草稿");
    }

    [Fact]
    public async Task 代答頁_列出對話_改處理方式與規則_核准草稿()
    {
        var x = await SetupAsync();
        await Snapshot(x.C, [Chat("1009", "周文彬", false, "下班了嗎"), Chat("g-09", "讀書會", true, "黃心怡：明天見")]);
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var page = await b.GetStringAsync("/relay?clientId=" + x.ClientId);
        Assert.Contains("周文彬", page);
        Assert.Contains("下班了嗎", page);
        Assert.Contains(x.Me.Name, await b.GetStringAsync("/relay?clientId=" + x.ClientId + "&tab=settings"));

        var id = await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId && c.Key == "g-09").Select(c => c.Id).FirstAsync());
        var r = await Html.PostFormAsync(b, "/relay?clientId=" + x.ClientId, "/relay?handler=mode", new Dictionary<string, string> { ["id"] = id.ToString(), ["mode"] = "Draft" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal(RelayMode.Draft, await f.DbAsync(db => db.RelayConversations.Where(c => c.Id == id).Select(c => c.Mode).FirstAsync()));

        // 規則：時段格式錯誤要說明；正確的存起來
        var bad = await Html.PostFormAsync(b, "/relay/conv/" + id, "/relay/conv/" + id, new Dictionary<string, string> { ["Mode"] = "Auto", ["Hours"] = "隨便寫" });
        Assert.Contains("回覆時段", await bad.Content.ReadAsStringAsync());
        await Html.PostFormAsync(b, "/relay/conv/" + id, "/relay/conv/" + id, new Dictionary<string, string>
        {
            ["Mode"] = "Auto", ["Include"] = "報表，數字", ["Exclude"] = "薪水", ["MentionOnly"] = "true", ["Hours"] = "一至五 09:00-18:00",
        });
        var conv = await f.DbAsync(db => db.RelayConversations.FirstAsync(c => c.Id == id));
        Assert.Equal((RelayMode.Auto, "報表，數字", "薪水", true, "一至五 09:00-18:00"), (conv.Mode, conv.Include, conv.Exclude, conv.MentionOnly, conv.ReplyHours));

        // 在收件匣核准草稿（改內容）
        f.Ai.Respond = p => FakeAi.For(p, x.Me.Name) ? FakeAi.Reply(["草稿內容"], urgency: 8) : FakeAi.Silent();
        await f.DbAsync(async db => { var c = await db.RelayConversations.FirstAsync(y => y.Id == id); c.Mode = RelayMode.Draft; c.Include = ""; c.MentionOnly = false; c.ReplyHours = ""; return await db.SaveChangesAsync(); });
        await Read(x.C, "g-09", "讀書會", true, "黃心怡：明天見", "上午 08:00", M("黃心怡", "明天見", "上午 08:00"));
        await StageOf(x.ClientId, "g-09");
        await Read(x.C, "g-09", "讀書會", true, "黃心怡：報表呢", "上午 08:01", M("黃心怡", "報表呢", "上午 08:01"));
        await TestFactory.Until(async () => (await x.C.GetJson("/api/relay/outbox"))["drafts"]!.AsArray().Count == 1, what: "草稿");
        var draftId = (await x.C.GetJson("/api/relay/outbox"))["drafts"]![0]!["id"]!.GetValue<long>();
        Assert.Contains("草稿內容", await b.GetStringAsync("/relay?clientId=" + x.ClientId + "&tab=drafts"));
        await Html.PostFormAsync(b, "/relay?clientId=" + x.ClientId, "/relay?handler=draft", new Dictionary<string, string>
        {
            ["clientId"] = x.ClientId.ToString(), ["id"] = draftId.ToString(), ["act"] = "send", ["text"] = "等我一下",
        });
        Assert.Equal("等我一下", (await x.C.GetJson("/api/relay/outbox"))["send"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task 面板_列表回應每個對話的處理方式與有沒有分身_可以直接設定()
    {
        var x = await SetupAsync();
        var snap = await Snapshot(x.C, [Chat("1010", "吳佳穎", false, "午安"), Chat("g-10", "羽球社", true, "陳建宏：週六打球")]);
        Assert.True(snap["hasPersona"]!.GetValue<bool>());
        Assert.Equal("Record", snap["modes"]!["1010"]!.GetValue<string>());

        var r = await x.C.PostAsJsonAsync("/api/relay/mode", new { platform = "teamplus", key = "g-10", mode = "Draft" });
        Assert.Equal("Draft", (await r.Content.ReadFromJsonAsync<JsonNode>())!.GetValue<string>());
        snap = await Snapshot(x.C, [Chat("1010", "吳佳穎", false, "午安"), Chat("g-10", "羽球社", true, "陳建宏：週六打球")]);
        Assert.Equal("Draft", snap["modes"]!["g-10"]!.GetValue<string>());
        Assert.Equal(["g-10"], snap["read"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.NotFound, (await x.C.PostAsJsonAsync("/api/relay/mode", new { platform = "teamplus", key = "沒有這個", mode = "Auto" })).StatusCode);

        // 沒選分身：告訴面板
        await f.DbAsync(async db => { (await db.RelayProfiles.FirstAsync(p => p.ClientId == x.ClientId)).RoleId = null; return await db.SaveChangesAsync(); });
        Assert.False((await Snapshot(x.C, []))["hasPersona"]!.GetValue<bool>());
    }

    [Fact]
    public async Task 擴充功能是舊版時_代答頁提醒重新載入()
    {
        var x = await SetupAsync();
        var r = await x.C.PostAsJsonAsync("/api/relay/snapshot", new { platform = "teamplus", me = "王小明", agent = "擴充功能 0.1.0，不切換對話", chats = Array.Empty<object>() });
        Assert.Equal(RoleStage.Server.Relay.RelayService.AgentVersion, (await r.Content.ReadFromJsonAsync<JsonNode>())!["agentVersion"]!.GetValue<string>());
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        Assert.Contains("擴充功能是舊版（0.1.0）", await b.GetStringAsync("/relay?clientId=" + x.ClientId));
        await x.C.PostAsJsonAsync("/api/relay/snapshot", new { platform = "teamplus", agent = "擴充功能 " + RoleStage.Server.Relay.RelayService.AgentVersion + "，不切換對話", chats = Array.Empty<object>() });
        Assert.DoesNotContain("擴充功能是舊版", await b.GetStringAsync("/relay?clientId=" + x.ClientId));
        // manifest.json 的版本和 RoleStage 認定的一致
        var manifest = await File.ReadAllTextAsync(Path.Combine(FindRepoRoot(), "extensions", "teamplus", "manifest.json"));
        Assert.Contains("\"version\": \"" + RoleStage.Server.Relay.RelayService.AgentVersion + "\"", manifest);
    }

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "RoleStage.sln"))) d = d.Parent;
        return d!.FullName;
    }

    [Fact]
    public async Task 只讀不回會讀但不回_忽略連預覽都不存_不代答與忽略不存訊息()
    {
        var x = await SetupAsync();
        var asked = 0;
        f.Ai.Respond = p => { if (FakeAi.For(p, x.Me.Name)) { Interlocked.Increment(ref asked); return FakeAi.Reply(["不該出現"], urgency: 9); } return FakeAi.Silent(); };
        await Snapshot(x.C, [Chat("1011", "蔡宗翰", false, "早"), Chat("1012", "許雅琪", false, "私事"), Chat("1013", "鄭凱文", false, "嗨")]);
        await SetAsync(x.ClientId, "1011", c => c.Mode = RelayMode.ReadOnly);
        (await x.C.PostAsJsonAsync("/api/relay/mode", new { platform = "teamplus", key = "1012", mode = "Ignore" })).EnsureSuccessStatusCode();
        var snap = await Snapshot(x.C, [Chat("1011", "蔡宗翰", false, "早"), Chat("1012", "許雅琪", false, "私事"), Chat("1013", "鄭凱文", false, "嗨")]);
        Assert.Equal(["1011"], snap["read"]!.AsArray().Select(k => k!.GetValue<string>()));
        var ignored = await f.DbAsync(db => db.RelayConversations.FirstAsync(c => c.ClientId == x.ClientId && c.Key == "1012"));
        Assert.Equal(("", "", 0, "許雅琪"), (ignored.Preview, ignored.PreviewTime, ignored.Unread, ignored.Name));

        // 只讀不回：存下訊息，新訊息也不回
        await Read(x.C, "1011", "蔡宗翰", false, "早", "上午 08:00", M("蔡宗翰", "早", "上午 08:00"));
        var sid = await StageOf(x.ClientId, "1011");
        await Read(x.C, "1011", "蔡宗翰", false, "今天要加班嗎", "上午 08:01", M("蔡宗翰", "早", "上午 08:00"), M("蔡宗翰", "今天要加班嗎", "上午 08:01"));
        await f.IdleAsync(sid);
        Assert.Equal(2, await f.DbAsync(db => db.StageMessages.CountAsync(m => m.StageId == sid && m.Kind == MessageKind.Human)));
        Assert.Equal(0, asked);

        // 不代答與忽略：擴充功能送來的訊息也不存
        Assert.Equal(0, (await Read(x.C, "1013", "鄭凱文", false, "嗨", "上午 09:00", M("鄭凱文", "嗨")))["added"]!.GetValue<int>());
        Assert.Equal(0, (await Read(x.C, "1012", "許雅琪", false, "私事", "上午 09:00", M("許雅琪", "私事")))["added"]!.GetValue<int>());
        Assert.Null(await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId && c.Key == "1013").Select(c => c.StageId).FirstAsync()));
    }

    [Fact]
    public async Task 代答的對話不自動寫進分身的記憶()
    {
        var x = await SetupAsync();
        var opt = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RoleStage.Server.Engine.EngineOptions>(f.Services);
        var worker = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RoleStage.Server.Stages.AutoMemoryWorker>(f.Services);
        await f.DbAsync(async db => { (await db.Roles.FirstAsync(r => r.Id == x.Me.Id)).AutoMemory = true; return await db.SaveChangesAsync(); });
        f.Ai.Respond = p => p.Contains("之後還想記得的重點") ? "記得我答應他下週交報告" : FakeAi.Silent();
        await Snapshot(x.C, [Chat("1014", "高志明", false, "跟你說")]);
        await SetAsync(x.ClientId, "1014", c => c.Mode = RelayMode.ReadOnly);
        await Read(x.C, "1014", "高志明", false, "跟你說", "下午 03:00", M("高志明", "跟你說", "下午 03:00"), M("高志明", "報告什麼時候好", "下午 03:01"));
        opt.AutoMemoryMinMessages = 1;
        opt.AutoMemoryQuietMinutes = 0;
        try
        {
            Assert.Equal(0, await worker.TickAsync(default));
            Assert.Equal("", await f.DbAsync(db => db.Roles.Where(r => r.Id == x.Me.Id).Select(r => r.Memory).FirstAsync()));
        }
        finally
        {
            opt.AutoMemoryMinMessages = 6;
            opt.AutoMemoryQuietMinutes = 30;
        }
    }

    [Fact]
    public async Task 從對話學習_整理成對話紀錄交給匯入對話_分身加上我的名字當別名()
    {
        var x = await SetupAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        await Snapshot(x.C, [Chat("g-15", "午餐團", true, "林冠宇：吃什麼")]);
        await SetAsync(x.ClientId, "g-15", c => c.Mode = RelayMode.ReadOnly);
        await Read(x.C, "g-15", "午餐團", true, "林冠宇：吃什麼", "上午 11:30",
            M("林冠宇", "今天吃什麼", "上午 11:30"), M("", "我想吃拉麵，上次那家不錯", "上午 11:31", mine: true), M("陳怡君", "好啊我也要", "上午 11:32"));
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var page = await b.GetStringAsync("/relay/learn?clientId=" + x.ClientId);
        Assert.Contains("午餐團", page);
        Assert.Contains("處理方式的說明", await b.GetStringAsync("/relay?clientId=" + x.ClientId));
        var id = await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId && c.Key == "g-15").Select(c => c.Id).FirstAsync());
        var r = await Html.PostFormAsync(b, "/relay/learn?clientId=" + x.ClientId, "/relay/learn", new Dictionary<string, string> { ["clientId"] = x.ClientId.ToString(), ["ids"] = id.ToString() });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var url = r.Headers.Location!.OriginalString;
        Assert.StartsWith("/roles/convert?pending=", url);
        var boot = await ScenarioImportTests.BootAsync(b, url);
        var text = boot["text"]!.GetValue<string>();
        Assert.Contains("【Team+ 群組：午餐團】", text);
        Assert.Contains("林冠宇：今天吃什麼", text);
        Assert.Contains("王小明：我想吃拉麵，上次那家不錯", text);
        Assert.Contains("陳怡君：好啊我也要", text);
        Assert.True(boot["autostart"]!.GetValue<bool>());
        Assert.Contains("王小明", await f.DbAsync(db => db.Roles.Where(y => y.Id == x.Me.Id).Select(y => y.Aliases).FirstAsync()));
    }

    [Fact]
    public async Task 面板看得到每個對話現在的狀況()
    {
        var x = await SetupAsync();
        var reply = false;
        f.Ai.Respond = p => FakeAi.For(p, x.Me.Name) && reply ? FakeAi.Reply(["好，我看一下"], urgency: 9) : FakeAi.Silent();
        string Act(System.Text.Json.Nodes.JsonNode snap, string key) => snap["activity"]![key]!.GetValue<string>();
        var list = new[] { Chat("1021", "周文傑", false, "在嗎") };
        await Snapshot(x.C, list);
        await SetAsync(x.ClientId, "1021", c => { c.Mode = RelayMode.Draft; c.Exclude = "請假"; });
        Assert.StartsWith("還沒讀過", Act(await Snapshot(x.C, list), "1021"));

        await Read(x.C, "1021", "周文傑", false, "在嗎", "上午 10:00", M("周文傑", "在嗎", "上午 10:00"));
        var sid = await StageOf(x.ClientId, "1021");
        Assert.StartsWith("等對方傳新訊息（讀到的都是之前的訊息", Act(await Snapshot(x.C, list), "1021"));

        // 規則擋下
        await Read(x.C, "1021", "周文傑", false, "我明天請假", "上午 10:01", M("周文傑", "在嗎", "上午 10:00"), M("周文傑", "我明天請假", "上午 10:01"));
        await f.IdleAsync(sid);
        Assert.Equal("對方有新訊息，但最後一則含有不回的字「請假」", Act(await Snapshot(x.C, list), "1021"));

        // 分身判斷不用回
        await Read(x.C, "1021", "周文傑", false, "好喔", "上午 10:02", M("周文傑", "我明天請假", "上午 10:01"), M("周文傑", "好喔", "上午 10:02"));
        await f.IdleAsync(sid);
        Assert.Equal("對方有新訊息，分身這次判斷不用回", Act(await Snapshot(x.C, list), "1021"));

        // 寫了草稿
        reply = true;
        await Read(x.C, "1021", "周文傑", false, "那報告呢", "上午 10:03", M("周文傑", "好喔", "上午 10:02"), M("周文傑", "那報告呢", "上午 10:03"));
        await f.IdleAsync(sid);
        Assert.Equal("1 則回覆等你確認或送出", Act(await Snapshot(x.C, list), "1021"));

        // 「代答」頁也看得到
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        Assert.Contains("1 則回覆等你確認或送出", await b.GetStringAsync("/relay?clientId=" + x.ClientId));
    }

    private static string AnalysisJson(params string[] names)
        => System.Text.Json.JsonSerializer.Serialize(new { roles = names.Select(n => new { name = n, persona = n + "的個性", skills = "", style = "", memory = "" }) },
            new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    [Fact]
    public async Task 學習不含分身代答的話_背景準備建議_確認後標成已處理()
    {
        var x = await SetupAsync();
        string? analyzed = null;
        f.Ai.Respond = p =>
        {
            if (p.Contains("【Team+ ")) { analyzed = p; return AnalysisJson("王小明", "吳佩珊"); }
            return FakeAi.For(p, x.Me.Name) ? FakeAi.Reply(["分身亂答的一句話"], urgency: 9) : FakeAi.Silent();
        };
        await Snapshot(x.C, [Chat("1031", "吳佩珊", false, "早")]);
        await SetAsync(x.ClientId, "1031", c => c.Mode = RelayMode.Auto);
        await Read(x.C, "1031", "吳佩珊", false, "早", "上午 09:00", M("吳佩珊", "早", "上午 09:00"));
        var sid = await StageOf(x.ClientId, "1031");
        await Read(x.C, "1031", "吳佩珊", false, "預算表呢", "上午 09:01", M("吳佩珊", "早", "上午 09:00"), M("吳佩珊", "預算表呢", "上午 09:01"));
        await f.IdleAsync(sid);
        // 分身自動回了一句（AI 寫的），我自己又打了一句
        Assert.True(await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.StageId == sid && m.Text == "分身亂答的一句話")));
        await Read(x.C, "1031", "吳佩珊", false, "您：我下午寄給你", "上午 09:05", M("吳佩珊", "早", "上午 09:00"), M("吳佩珊", "預算表呢", "上午 09:01"),
            M("", "我下午寄給你，數字還在對", "上午 09:05", mine: true));

        var learn = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(f.Services);
        RoleStage.Data.Entities.RelaySuggestion? sug;
        var opt = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RoleStage.Server.Engine.EngineOptions>(f.Services);
        using (var scope = learn.CreateScope())
        {
            var l = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RoleStage.Server.Relay.RelayLearn>(scope.ServiceProvider);
            // 新訊息不夠多（預設 30 則）：不準備
            Assert.Null(await l.PrepareAsync(x.ClientId, default));
            opt.RelayLearnMinMessages = 3;
            try { sug = await l.PrepareAsync(x.ClientId, default); }
            finally { opt.RelayLearnMinMessages = 30; }
            Assert.NotNull(sug);
            // 還有沒處理的建議：不再準備
            Assert.Null(await l.PrepareAsync(x.ClientId, default, force: true));
        }
        Assert.Contains("王小明：我下午寄給你，數字還在對", analyzed);
        Assert.Contains("吳佩珊：預算表呢", analyzed);
        Assert.DoesNotContain("分身亂答的一句話", analyzed);
        Assert.Contains("吳佩珊 3 則", sug!.Summary);
        Assert.Contains("分析出：王小明、吳佩珊", sug.Summary);
        Assert.True(await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId && c.Key == "1031").Select(c => c.LearnedSeq).FirstAsync()) > 0);

        // 面板看得到有建議；代答頁列出；確認畫面直接帶分析結果
        Assert.Equal(1, (await Snapshot(x.C, [Chat("1031", "吳佩珊", false, "您：我下午寄給你")]))["suggestions"]!.GetValue<int>());
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        Assert.Contains("/roles/convert?suggestion=" + sug.Id, await b.GetStringAsync("/relay?clientId=" + x.ClientId + "&tab=learn"));
        var boot = await ScenarioImportTests.BootAsync(b, "/roles/convert?suggestion=" + sug.Id);
        Assert.Equal(sug.Id, boot["preset"]!["id"]!.GetValue<int>());
        Assert.Contains("吳佩珊", boot["preset"]!["raw"]!.GetValue<string>());

        // 確認寫入（新建吳佩珊）：建議標成已處理
        var commit = new HttpRequestMessage(HttpMethod.Post, "/api/admin/conversation/commit")
        {
            Content = JsonContent.Create(new
            {
                pk = false, roomName = "", topic = "", makeRoom = false, suggestion = sug.Id,
                roles = new object[] { new { action = "skip", name = "王小明", labels = new[] { "王小明" } }, new { action = "new", name = "吳佩珊" + sug.Id, labels = new[] { "吳佩珊" }, persona = "吳佩珊的個性", tags = new[] { "Team+ 聯絡人" } } },
                merges = Array.Empty<object>(), messages = Array.Empty<object>(),
            }),
        };
        commit.Headers.Add("X-RoleStage", "1");
        (await b.SendAsync(commit)).EnsureSuccessStatusCode();
        Assert.Equal(RoleStage.Data.Entities.RelaySuggestionStatus.Done, await f.DbAsync(db => db.RelaySuggestions.Where(s => s.Id == sug.Id).Select(s => s.Status).FirstAsync()));
        Assert.True(await f.DbAsync(db => db.Roles.AnyAsync(r => r.Name == "吳佩珊" + sug.Id)));
        Assert.Equal(0, (await Snapshot(x.C, [Chat("1031", "吳佩珊", false, "您：我下午寄給你")]))["suggestions"]!.GetValue<int>());

        // 自己選對話學習：一樣不含分身代答的話
        var id = await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId && c.Key == "1031").Select(c => c.Id).FirstAsync());
        var r = await Html.PostFormAsync(b, "/relay/learn?clientId=" + x.ClientId, "/relay/learn", new Dictionary<string, string> { ["clientId"] = x.ClientId.ToString(), ["ids"] = id.ToString() });
        var text = (await ScenarioImportTests.BootAsync(b, r.Headers.Location!.OriginalString))["text"]!.GetValue<string>();
        Assert.Contains("王小明：我下午寄給你", text);
        Assert.DoesNotContain("分身亂答的一句話", text);
    }

    [Fact]
    public async Task 相片附在訊息上_回覆加上引用()
    {
        var x = await SetupAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        await Snapshot(x.C, [Chat("1041", "蕭明哲", false, "傳送了相片")]);
        await SetAsync(x.ClientId, "1041", c => c.Mode = RelayMode.ReadOnly);
        const string png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
        await Read(x.C, "1041", "蕭明哲", false, "傳送了相片", "上午 10:00",
            new { date = "2026-12-23", time = "上午 10:00", sender = "蕭明哲", text = "（傳送了相片）", mine = false, image = png },
            new { date = "2026-12-23", time = "上午 10:01", sender = "蕭明哲", text = "這張圖的第三欄", mine = false, quote = "王小明：先看報表" },
            new { date = "2026-12-23", time = "上午 10:02", sender = "蕭明哲", text = "（傳送了相片）", mine = false, image = "data:image/png;base64,不是圖" });
        var sid = await StageOf(x.ClientId, "1041");
        var msgs = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == sid && m.Kind == MessageKind.Human).OrderBy(m => m.Seq).ToListAsync());
        Assert.Equal(3, msgs.Count);
        var img = Assert.Single(ImageIdList.Parse(msgs[0].ImageIds));
        Assert.Equal("image/png", await f.DbAsync(db => db.StageImages.Where(i => i.Id == img).Select(i => i.MediaType).FirstAsync()));
        Assert.Equal("（回覆「王小明：先看報表」）這張圖的第三欄", msgs[1].Text);
        Assert.Null(msgs[2].ImageIds);
        // 再讀一次：之前沒抓到相片的那則補上；自己傳的相片附在分身的發言上
        await Read(x.C, "1041", "蕭明哲", false, "您：傳送了相片", "上午 10:05",
            new { date = "2026-12-23", time = "上午 10:00", sender = "蕭明哲", text = "（傳送了相片）", mine = false, image = png },
            new { date = "2026-12-23", time = "上午 10:01", sender = "蕭明哲", text = "這張圖的第三欄", mine = false, quote = "王小明：先看報表" },
            new { date = "2026-12-23", time = "上午 10:02", sender = "蕭明哲", text = "（傳送了相片）", mine = false, image = png },
            new { date = "2026-12-23", time = "上午 10:05", sender = "", text = "（傳送了相片）", mine = true, image = png });
        Assert.Single(ImageIdList.Parse(await f.DbAsync(db => db.StageMessages.Where(m => m.Id == msgs[2].Id).Select(m => m.ImageIds).FirstAsync())));
        Assert.Equal(msgs[0].ImageIds, await f.DbAsync(db => db.StageMessages.Where(m => m.Id == msgs[0].Id).Select(m => m.ImageIds).FirstAsync()));
        var mineMsg = await f.DbAsync(db => db.StageMessages.SingleAsync(m => m.StageId == sid && m.Kind == MessageKind.Role));
        Assert.Equal(OutboundState.None, mineMsg.OutboundState);
        var mineImg = Assert.Single(ImageIdList.Parse(mineMsg.ImageIds));

        // 對話頁看得到附圖；完整備份帶著圖片本身
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var conv = await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId && c.Key == "1041").Select(c => c.Id).FirstAsync());
        var page = await b.GetStringAsync("/relay/conv/" + conv);
        Assert.Contains("/api/admin/images/" + img, page);
        Assert.Contains("/api/admin/images/" + mineImg, page);
        using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(f.Services).CreateScope();
        var export = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RoleStage.Server.Stages.StageExport>(scope.ServiceProvider);
        var backup = JsonNode.Parse(await export.BackupAsync([sid], default))!;
        Assert.StartsWith("data:image/png;base64,", backup["images"]!["i" + mineImg]!.GetValue<string>());
    }

    [Fact]
    public async Task 對話列表_記住Team加的順序_批次設定處理方式與標籤_不影響別人的對話()
    {
        var x = await SetupAsync();
        var other = await SetupAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        await Snapshot(x.C, [Chat("1051", "財務群", true, "a"), Chat("1052", "游志偉", false, "b"), Chat("1053", "倉庫群", true, "c")]);
        await Snapshot(other.C, [Chat("1051", "別人的財務群", true, "z")]);
        var convs = await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId).ToDictionaryAsync(c => c.Key));
        Assert.Equal((0, 1, 2), (convs["1051"].ListOrder, convs["1052"].ListOrder, convs["1053"].ListOrder));
        var otherId = await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == other.ClientId).Select(c => c.Id).FirstAsync());

        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var url = "/relay?clientId=" + x.ClientId;
        async Task Batch(string act, string? tag = null, string mode = "Record", params int[] ids)
        {
            var form = new List<KeyValuePair<string, string>> { new("clientId", x.ClientId.ToString()), new("act", act), new("mode", mode), new("tag", tag ?? "") };
            form.AddRange(ids.Select(i => new KeyValuePair<string, string>("ids", i.ToString())));
            var page = await b.GetStringAsync(url);
            var token = System.Text.RegularExpressions.Regex.Match(page, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
            form.Add(new("__RequestVerificationToken", token));
            Assert.Equal(HttpStatusCode.Redirect, (await b.PostAsync(url + "&handler=batch", new FormUrlEncodedContent(form))).StatusCode);
        }
        await Batch("mode", mode: "ReadOnly", ids: [convs["1051"].Id, convs["1053"].Id, otherId]);
        await Batch("addtag", "ERP", ids: [convs["1051"].Id, convs["1052"].Id, otherId]);
        await Batch("addtag", "erp", ids: [convs["1051"].Id]);
        await Batch("removetag", "ERP", ids: [convs["1052"].Id]);
        var after = await f.DbAsync(db => db.RelayConversations.Where(c => c.ClientId == x.ClientId).ToDictionaryAsync(c => c.Key));
        Assert.Equal((RelayMode.ReadOnly, RelayMode.Record, RelayMode.ReadOnly), (after["1051"].Mode, after["1052"].Mode, after["1053"].Mode));
        Assert.Equal(("ERP", ""), (after["1051"].Tags, after["1052"].Tags));
        // 沒選處理方式：不改
        await Batch("mode", mode: "", ids: [convs["1051"].Id]);
        Assert.Equal(RelayMode.ReadOnly, await f.DbAsync(db => db.RelayConversations.Where(c => c.Id == convs["1051"].Id).Select(c => c.Mode).FirstAsync()));
        var theirs = await f.DbAsync(db => db.RelayConversations.FirstAsync(c => c.Id == otherId));
        Assert.Equal((RelayMode.Record, ""), (theirs.Mode, theirs.Tags));

        // 對話頁編輯標籤；代答頁的篩選看得到標籤
        var conv = after["1053"].Id;
        var r = await Html.PostFormAsync(b, "/relay/conv/" + conv, "/relay/conv/" + conv, new Dictionary<string, string> { ["Mode"] = "ReadOnly", ["TagText"] = "倉儲、 重要 ,倉儲,這個標籤名稱超過二十個字一定會被截斷的那種" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("倉儲\n重要\n這個標籤名稱超過二十個字一定會被截斷的那", await f.DbAsync(db => db.RelayConversations.Where(c => c.Id == conv).Select(c => c.Tags).FirstAsync()));
        var html = await b.GetStringAsync(url);
        Assert.Contains("<option value=\"倉儲\">倉儲</option>", html);
        Assert.Contains("data-lt-tag=\"ERP\"", html);
    }

    [Fact]
    public async Task 各平台習慣_編輯頁存下_在那個平台發言時加進發言習慣_備份帶著()
    {
        var x = await SetupAsync();
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var r = await Html.PostFormAsync(b, "/roles/edit/" + x.Me.Id, "/roles/edit/" + x.Me.Id, new Dictionary<string, string>
        {
            ["Role.Name"] = x.Me.Name, ["Role.Tier"] = "default", ["Role.Persona"] = "我自己：後端工程師，說話簡短", ["Role.Style"] = "簡短",
            ["Habits[teamplus]"] = "回同事都用「收到」開頭", ["Habits[threads]"] = "  ",
        });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal(["teamplus"], await f.DbAsync(db => db.RolePlatformHabits.Where(h => h.RoleId == x.Me.Id).Select(h => h.Platform).ToListAsync()));
        Assert.Contains("回同事都用「收到」開頭", await b.GetStringAsync("/roles/edit/" + x.Me.Id));

        // 在 Team+ 的對話發言：提示裡的發言習慣加上在 Team+ 的習慣
        string? prompt = null;
        f.Ai.Respond = p => { if (FakeAi.For(p, x.Me.Name)) { prompt = p; return FakeAi.Reply(["收到，我看看"], urgency: 9); } return FakeAi.Silent(); };
        await Snapshot(x.C, [Chat("1061", "賴俊男", false, "在嗎")]);
        await SetAsync(x.ClientId, "1061", c => c.Mode = RelayMode.Draft);
        await Read(x.C, "1061", "賴俊男", false, "在嗎", "上午 10:00", M("賴俊男", "在嗎", "上午 10:00"));
        var sid = await StageOf(x.ClientId, "1061");
        await Read(x.C, "1061", "賴俊男", false, "報表好了嗎", "上午 10:01", M("賴俊男", "在嗎", "上午 10:00"), M("賴俊男", "報表好了嗎", "上午 10:01"));
        await f.IdleAsync(sid);
        Assert.NotNull(prompt);
        Assert.Contains("簡短\n在 Team+ 上：回同事都用「收到」開頭", prompt);

        // 完整備份帶著
        using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(f.Services).CreateScope();
        var export = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RoleStage.Server.Stages.StageExport>(scope.ServiceProvider);
        var backup = JsonNode.Parse(await export.BackupAsync([], default))!;
        var me = backup["roles"]!.AsArray().First(y => y!["name"]!.GetValue<string>() == x.Me.Name)!;
        Assert.Equal("回同事都用「收到」開頭", me["rsPlatformHabits"]!["teamplus"]!.GetValue<string>());

        // 平台總覽頁
        var hub = await b.GetStringAsync("/platforms");
        Assert.Contains("href=\"/relay\"", hub);
        Assert.Contains("規劃中", hub);
    }
}
