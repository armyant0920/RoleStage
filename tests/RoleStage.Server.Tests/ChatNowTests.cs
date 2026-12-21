using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data.Entities;
using RoleStage.Server.Channels;

namespace RoleStage.Server.Tests;

/// <summary>
/// ChatNow 接頭（DESIGN 4.5）：登記角色機器人、群組綁定場次、Webhook（簽章、去重）、角色的發言用機器人送回 ChatNow、
/// 收回與成員變動、補齊；私密內容不會送到 ChatNow。ChatNow 是假的（FakeChatNow）。
/// </summary>
public class ChatNowTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string Secret = "whsec_測試用密鑰";
    private static int _conv = 4000;

    private sealed record Setup(HttpClient C, int ClientId, long Conv, Role A, Role B, int BotA, int BotB, int StageId);

    /// <summary>連線、兩個角色的機器人、群組裡有一位真人（1）、另一個機器人（2）和兩個角色機器人。</summary>
    private async Task<Setup> SetupAsync()
    {
        var conv = Interlocked.Increment(ref _conv);
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4], persona: "阿哲的祕密人格：曾經被裁員", memory: "阿哲的祕密記憶");
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4], persona: "美玲的祕密人格");
        var botA = 100 + conv * 10 % 1000 + 1;
        var botB = botA + 1;
        var c = await f.ClientAsync("ChatNow" + conv);
        var con = await c.PutAsJsonAsync("/api/chatnow/connection", new { chatNowUrl = "http://chatnow.test/" });
        con.EnsureSuccessStatusCode();
        var webhook = (await con.Json())["webhookUrl"]!.GetValue<string>();
        var cid = int.Parse(webhook.Split('/').Last());
        foreach (var (role, bot) in new[] { (a, botA), (b, botB) })
            (await c.PutAsJsonAsync($"/api/chatnow/role-bots/{role.Id}", new { botUserId = bot, token = FakeChatNow.Token(bot), webhookSecret = Secret })).EnsureSuccessStatusCode();
        f.ChatNow.Members[conv] = [(1, "小林", false), (2, "提醒機器人", true), (botA, a.Name, true), (botB, b.Name, true)];
        foreach (var role in new[] { a, b })
            (await c.PostAsJsonAsync($"/api/chatnow/conversations/{conv}/roles", new { roleId = role.Id, conversationName = "專案群組", host = new { userId = 1, name = "小林" } })).EnsureSuccessStatusCode();
        var stageId = (await c.GetJson($"/api/chatnow/conversations/{conv}"))["stageId"]!.GetValue<int>();
        await f.DbAsync(async db => { var s = await db.Stages.FirstAsync(x => x.Id == stageId); s.QuietSeconds = 0; s.MaxTurns = 2; return await db.SaveChangesAsync(); });
        return new Setup(c, cid, conv, a, b, botA, botB, stageId);
    }

    private static long _msg = 50_000;
    private static long _evt;

    /// <summary>以 ChatNow 的格式簽章送出 Webhook。</summary>
    private async Task<HttpResponseMessage> Hook(int clientId, int botUserId, string ev, object data, string secret = Secret, long? ts = null, string? id = null)
    {
        var body = JsonSerializer.Serialize(new { id = id ?? "evt_" + Interlocked.Increment(ref _evt), @event = ev, botUserId, createdAt = DateTime.UtcNow, data },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var t = (ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString();
        var sig = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(t + "." + body))).ToLowerInvariant();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/chatnow/webhook/" + clientId) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-ChatNow-Event", ev);
        req.Headers.Add("X-ChatNow-Timestamp", t);
        req.Headers.Add("X-ChatNow-Signature", sig);
        return await f.CreateClient().SendAsync(req);
    }

    private static object Msg(long conv, long id, int sender, string name, string text, bool deleted = false, string kind = "Text")
        => new { id, conversationId = conv, senderId = sender, senderName = name, kind, content = text, createdAt = DateTime.UtcNow, deleted, attachments = Array.Empty<object>() };

    [Fact]
    public async Task 綁定群組_建立場次_成員對應成真人與不在場的機器人()
    {
        var x = await SetupAsync();
        var s = await f.DbAsync(db => db.Stages.Include(y => y.Roles).Include(y => y.Humans).SingleAsync(y => y.Id == x.StageId));
        Assert.Equal((StageChannel.ChatNow, x.Conv, "專案群組"), (s.Channel, s.ChannelConversationId, s.Name));
        Assert.Equal([x.A.Id, x.B.Id], s.Roles.OrderBy(r => r.Position).Select(r => r.RoleId));
        Assert.Equal("cn-u-1", s.HostExternalId);
        // 聊天群組的場次預設真人速度；正在輸入用角色自己的機器人送出
        Assert.Equal(StagePacing.Human, s.Pacing);
        using (var scope = f.Services.CreateScope())
        {
            var ch = scope.ServiceProvider.GetServices<IStageChannel>().Single(c => c.Kind == StageChannel.ChatNow);
            await ch.TypingAsync(x.StageId, x.B.Id, default);
        }
        Assert.Contains((x.BotB, x.Conv), f.ChatNow.Typing);
        Assert.Contains(s.Humans, h => h.ExternalId == "cn-u-1" && h.Name == "小林" && h.Present);
        Assert.Contains(s.Humans, h => h.ExternalId == "cn-bot-2" && !h.Present);
        Assert.DoesNotContain(s.Humans, h => h.ExternalId.EndsWith("-" + x.BotA));
        // 同一個群組再加一次不會多一場
        (await x.C.PostAsJsonAsync($"/api/chatnow/conversations/{x.Conv}/roles", new { roleId = x.A.Id })).EnsureSuccessStatusCode();
        Assert.Equal(1, await f.DbAsync(db => db.Stages.CountAsync(y => y.ChannelConversationId == x.Conv)));
        // 沒有登記機器人的角色不能加入
        var c = await f.AddRoleAsync("沒有機器人" + Guid.NewGuid().ToString("N")[..4]);
        var r = await x.C.PostAsJsonAsync($"/api/chatnow/conversations/{x.Conv}/roles", new { roleId = c.Id });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("role_bot_missing", JsonNode.Parse(await r.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        // 權杖與密鑰加密存放
        var bot = await f.DbAsync(db => db.ChatNowBots.SingleAsync(y => y.ClientId == x.ClientId && y.RoleId == x.A.Id));
        Assert.DoesNotContain("cnb_", bot.Token);
        Assert.DoesNotContain("whsec_", bot.WebhookSecret);
        // 別的用戶端看不到這個群組
        var other = await f.ClientAsync("別的站台");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/chatnow/conversations/{x.Conv}")).StatusCode);
    }

    [Fact]
    public async Task 真人說話_每個機器人各收到一次只記一次_角色用自己的機器人回到群組()
    {
        var x = await SetupAsync();
        f.Ai.Respond = p => FakeAi.For(p, x.A.Name) ? FakeAi.Reply(["這週可以先做 @小林 說的那個"], urgency: 8, thought: "阿哲心裡的祕密想法") : FakeAi.Silent();
        var id = Interlocked.Increment(ref _msg);
        var m = Msg(x.Conv, id, 1, "小林", "大家覺得這週能上線嗎？");
        Assert.Equal(HttpStatusCode.OK, (await Hook(x.ClientId, x.BotA, "MessageCreated", m)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Hook(x.ClientId, x.BotB, "MessageCreated", m)).StatusCode);
        await TestFactory.Until(() => Task.FromResult(f.ChatNow.Messages.Any(s => s.ConversationId == x.Conv)), what: "角色回到 ChatNow");
        await f.IdleAsync(x.StageId);
        Assert.Equal(1, await f.DbAsync(db => db.StageMessages.CountAsync(y => y.StageId == x.StageId && y.ExternalId == "cn-msg-" + id)));

        var sent = f.ChatNow.Messages.Where(s => s.ConversationId == x.Conv).ToList();
        Assert.All(sent, s => Assert.Equal(x.BotA, s.BotUserId));
        Assert.Equal("這週可以先做 @小林 說的那個", sent[0].Content);
        Assert.Equal([1], sent[0].Mentions);
        var row = await f.DbAsync(db => db.StageMessages.FirstAsync(y => y.StageId == x.StageId && y.Kind == MessageKind.Role));
        Assert.Equal(OutboundState.Sent, row.OutboundState);
        Assert.Equal("rs-" + x.StageId + "-" + row.Seq, sent[0].ClientMessageId);
        Assert.Equal("cn-msg-" + sent[0].MessageId, row.ExternalId);

        // 角色機器人自己的發言回到其他機器人的 Webhook：略過，不會變成真人的話
        Assert.Equal(HttpStatusCode.OK, (await Hook(x.ClientId, x.BotB, "MessageCreated", Msg(x.Conv, sent[0].MessageId, x.BotA, x.A.Name, sent[0].Content))).StatusCode);
        await Task.Delay(300);
        Assert.Equal(1, await f.DbAsync(db => db.StageMessages.CountAsync(y => y.StageId == x.StageId && y.Kind == MessageKind.Human)));

        // 送到 ChatNow 的只有公開發言，沒有任何私密內容
        Assert.All(f.ChatNow.Bodies, b => Assert.DoesNotContain("祕密", b));
    }

    [Fact]
    public async Task 簽章錯誤_時間太舊_不認得的機器人_都拒絕_重送的事件只處理一次()
    {
        var x = await SetupAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        var m = Msg(x.Conv, Interlocked.Increment(ref _msg), 1, "小林", "測試");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Hook(x.ClientId, x.BotA, "MessageCreated", m, secret: "whsec_錯的")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Hook(x.ClientId, x.BotA, "MessageCreated", m, ts: DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Hook(x.ClientId, 999_999, "MessageCreated", m)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Hook(x.ClientId + 1000, x.BotA, "MessageCreated", m)).StatusCode);
        await Task.Delay(200);
        Assert.Equal(0, await f.DbAsync(db => db.StageMessages.CountAsync(y => y.StageId == x.StageId && y.Kind == MessageKind.Human)));

        // 同一個事件 id 重送：只處理一次（另外訊息編號也去重）
        var ev = "evt_retry_" + Guid.NewGuid().ToString("N")[..6];
        Assert.Equal(HttpStatusCode.OK, (await Hook(x.ClientId, x.BotA, "MessageCreated", m, id: ev)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Hook(x.ClientId, x.BotA, "MessageCreated", m, id: ev)).StatusCode);
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(y => y.StageId == x.StageId && y.Kind == MessageKind.Human)), what: "訊息寫入");
        await Task.Delay(200);
        Assert.Equal(1, await f.DbAsync(db => db.StageMessages.CountAsync(y => y.StageId == x.StageId && y.Kind == MessageKind.Human)));
    }

    [Fact]
    public async Task 收回與編輯同步_角色被移出群組就離開這場()
    {
        var x = await SetupAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        var id = Interlocked.Increment(ref _msg);
        await Hook(x.ClientId, x.BotA, "MessageCreated", Msg(x.Conv, id, 1, "小林", "原本的話"));
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(y => y.ExternalId == "cn-msg-" + id && y.StageId == x.StageId)), what: "訊息寫入");
        await Hook(x.ClientId, x.BotA, "MessageUpdated", Msg(x.Conv, id, 1, "小林", "改過的話"));
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(y => y.ExternalId == "cn-msg-" + id && y.Text == "改過的話")), what: "編輯同步");
        await Hook(x.ClientId, x.BotA, "MessageUpdated", Msg(x.Conv, id, 1, "小林", "", deleted: true));
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(y => y.ExternalId == "cn-msg-" + id && y.RetractedAt != null)), what: "收回同步");

        // 美玲的機器人被移出群組
        await Hook(x.ClientId, x.BotB, "ConversationRemoved", new { conversationId = x.Conv });
        await TestFactory.Until(async () => !await f.DbAsync(db => db.StageRoles.AnyAsync(y => y.StageId == x.StageId && y.RoleId == x.B.Id)), what: "美玲離開");
        // 成員變動：阿哲的機器人也不在名單上了
        f.ChatNow.Members[x.Conv] = [(1, "小林（改名）", false)];
        await Hook(x.ClientId, x.BotA, "ConversationUpdated", new { conversationId = x.Conv });
        await TestFactory.Until(async () => !await f.DbAsync(db => db.StageRoles.AnyAsync(y => y.StageId == x.StageId)), what: "阿哲離開");
        Assert.Equal("小林（改名）", await f.DbAsync(db => db.StageHumans.Where(h => h.StageId == x.StageId && h.ExternalId == "cn-u-1").Select(h => h.Name).SingleAsync()));
    }

    [Fact]
    public async Task 送出暫時失敗會重試_永久失敗記下原因()
    {
        var x = await SetupAsync();
        var n = 0;
        f.Ai.Respond = p => FakeAi.For(p, x.A.Name) ? FakeAi.Reply(["第" + Interlocked.Increment(ref n) + "句"], urgency: 8) : FakeAi.Silent();
        f.ChatNow.NextSendStatus.Enqueue(HttpStatusCode.TooManyRequests);
        await Hook(x.ClientId, x.BotA, "MessageCreated", Msg(x.Conv, Interlocked.Increment(ref _msg), 1, "小林", "開始"));
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(y => y.StageId == x.StageId && y.Kind == MessageKind.Role && y.OutboundState == OutboundState.Sent)), 20000, "429 之後重試成功");
        await f.IdleAsync(x.StageId);

        f.ChatNow.NextSendStatus.Enqueue(HttpStatusCode.Forbidden);
        await Hook(x.ClientId, x.BotA, "MessageCreated", Msg(x.Conv, Interlocked.Increment(ref _msg), 1, "小林", "再一句"));
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(y => y.StageId == x.StageId && y.OutboundState == OutboundState.Failed)), what: "403 記成失敗");
        var failed = await f.DbAsync(db => db.StageMessages.FirstAsync(y => y.StageId == x.StageId && y.OutboundState == OutboundState.Failed));
        Assert.StartsWith("ChatNow 回應 403", failed.OutboundError);
        Assert.True(await f.DbAsync(db => db.StageMessages.AnyAsync(y => y.StageId == x.StageId && y.HostOnly && y.Text.Contains("沒有送到聊天群組：ChatNow 回應 403"))));
    }

    [Fact]
    public async Task 補齊錯過的訊息_重複補齊不會重複記()
    {
        var x = await SetupAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        var id1 = Interlocked.Increment(ref _msg);
        var id2 = Interlocked.Increment(ref _msg);
        f.ChatNow.History[x.Conv] =
        [
            JsonNode.Parse(JsonSerializer.Serialize(Msg(x.Conv, id1, 1, "小林", "Webhook 漏掉的第一句"), new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject(),
            JsonNode.Parse(JsonSerializer.Serialize(Msg(x.Conv, id2, 1, "小林", "Webhook 漏掉的第二句"), new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject(),
        ];
        for (var i = 0; i < 2; i++)
        {
            using var scope = f.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ChatNowService>().CatchUpAsync(x.StageId, default);
        }
        var texts = await f.DbAsync(db => db.StageMessages.Where(y => y.StageId == x.StageId && y.Kind == MessageKind.Human).OrderBy(y => y.Seq).Select(y => y.Text).ToListAsync());
        Assert.Equal(["Webhook 漏掉的第一句", "Webhook 漏掉的第二句"], texts);
        Assert.Equal(id2, await f.DbAsync(db => db.Stages.Where(y => y.Id == x.StageId).Select(y => y.ChannelCursor).SingleAsync()));
    }

    [Fact]
    public async Task 主持連結_這個人成為主持人()
    {
        var x = await SetupAsync();
        var link = await x.C.PostJson($"/api/chatnow/conversations/{x.Conv}/host-link", new { userId = 7, name = "王經理" });
        Assert.Contains("/host-enter?t=", link["url"]!.GetValue<string>());
        Assert.Equal("cn-u-7", await f.DbAsync(db => db.Stages.Where(y => y.Id == x.StageId).Select(y => y.HostExternalId).SingleAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await x.C.PostAsJsonAsync("/api/chatnow/conversations/987654/host-link", new { userId = 7 })).StatusCode);
    }

    [Fact]
    public async Task 主持頁不能直接加入移出角色或以真人發言_旁白由第一個角色的機器人送到群組()
    {
        var x = await SetupAsync();
        f.Ai.Respond = _ => FakeAi.Silent();
        var web = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(web);
        web.DefaultRequestHeaders.Add("X-RoleStage", "1");
        var other = await f.AddRoleAsync("場外" + Guid.NewGuid().ToString("N")[..4]);
        foreach (var r in new[]
        {
            await web.PostAsJsonAsync($"/api/stages/{x.StageId}/host/roles", new { roleId = other.Id }),
            await web.DeleteAsync($"/api/stages/{x.StageId}/host/roles/{x.A.Id}"),
            await web.PostAsJsonAsync($"/api/stages/{x.StageId}/host/as-human", new { human = new { externalId = "cn-u-1", name = "小林" }, text = "主持頁冒充真人" }),
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            Assert.Equal("channel_managed", JsonNode.Parse(await r.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        }
        Assert.Equal("ChatNow", (await web.GetJson($"/api/stages/{x.StageId}/host"))["channel"]!.GetValue<string>());

        (await web.PostAsJsonAsync($"/api/stages/{x.StageId}/host/narrate", new { text = "會議室的投影機突然壞了" })).EnsureSuccessStatusCode();
        await TestFactory.Until(() => Task.FromResult(f.ChatNow.Messages.Any(m => m.ConversationId == x.Conv && m.Content == "【旁白】會議室的投影機突然壞了")), what: "旁白送到群組");
        Assert.Equal(x.BotA, f.ChatNow.Messages.Single(m => m.ConversationId == x.Conv && m.Content.StartsWith("【旁白】", StringComparison.Ordinal)).BotUserId);
    }
}

