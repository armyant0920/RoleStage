using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data.Entities;
using RoleStage.Server.Channels;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Tests;

/// <summary>
/// 角色帳號以一般使用者的身分被邀進群組或收到私訊：RoleStage 自動開場；成員名單決定角色進出；
/// 回覆時段外不回話、顯示離線，時段開始時接著回。ChatNow 是假的（FakeChatNow）。
/// </summary>
public class ChatNowAccountsTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string Secret = "whsec_帳號測試";
    private static int _conv = 7000;
    private static long _msg = 70_000;
    private static long _evt;

    private sealed record Ctx(HttpClient C, int ClientId, Role A, Role B, int BotA, int BotB);

    private async Task<Ctx> ConnectAsync()
    {
        var n = Interlocked.Increment(ref _conv);
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4], persona: "阿哲的祕密人格");
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4], persona: "美玲的祕密人格");
        var botA = 3000 + n * 2;
        var botB = botA + 1;
        var c = await f.ClientAsync("ChatNow 帳號" + n);
        var con = await c.PutAsJsonAsync("/api/chatnow/connection", new { chatNowUrl = "http://chatnow.test/" });
        con.EnsureSuccessStatusCode();
        var cid = int.Parse((await con.Json())["webhookUrl"]!.GetValue<string>().Split('/').Last());
        foreach (var (role, bot) in new[] { (a, botA), (b, botB) })
            (await c.PutAsJsonAsync($"/api/chatnow/role-bots/{role.Id}", new { botUserId = bot, token = FakeChatNow.Token(bot), webhookSecret = Secret })).EnsureSuccessStatusCode();
        return new Ctx(c, cid, a, b, botA, botB);
    }

    private async Task Hook(int clientId, int botUserId, string ev, object data)
    {
        var body = JsonSerializer.Serialize(new { id = "evt_a" + Interlocked.Increment(ref _evt), @event = ev, botUserId, createdAt = DateTime.UtcNow, data },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var sig = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(t + "." + body))).ToLowerInvariant();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/chatnow/webhook/" + clientId) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-ChatNow-Event", ev);
        req.Headers.Add("X-ChatNow-Timestamp", t);
        req.Headers.Add("X-ChatNow-Signature", sig);
        (await f.CreateClient().SendAsync(req)).EnsureSuccessStatusCode();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> LastMsg = new();
    private static long _msgOf(long conv) => LastMsg.GetValueOrDefault(conv);

    private static object Msg(long conv, int sender, string name, string text, string kind = "Text")
        => new { id = LastMsg[conv] = Interlocked.Increment(ref _msg), conversationId = conv, senderId = sender, senderName = name, kind, content = text, createdAt = DateTime.UtcNow, deleted = false, attachments = Array.Empty<object>() };

    private Task<Stage?> StageAsync(int clientId, long conv)
        => f.DbAsync(db => db.Stages.Include(s => s.Roles).Include(s => s.Humans).FirstOrDefaultAsync(s => s.ClientId == clientId && s.ChannelConversationId == conv));

    [Fact]
    public async Task 角色帳號被邀進群組_自動開場_主持人是群組擁有者_之後被邀的角色跟著加入()
    {
        var x = await ConnectAsync();
        var conv = Interlocked.Increment(ref _conv);
        f.ChatNow.Conversations[conv] = ("Group", "週末出遊", null, null);
        f.ChatNow.Owners[conv] = 21;
        f.ChatNow.Members[conv] = [(21, "小芳", false), (22, "阿德", false), (x.BotA, "林哲", false)];

        // 兩個事件同時來（例如加入的系統訊息與群組更新）：只開一場
        await Task.WhenAll(
            Hook(x.ClientId, x.BotA, "MessageCreated", Msg(conv, 22, "阿德", "阿德 邀請 林哲 加入群組", kind: "System")),
            Hook(x.ClientId, x.BotA, "ConversationUpdated", new { conversationId = conv }));
        await TestFactory.Until(async () => await StageAsync(x.ClientId, conv) != null, what: "自動開場");
        await TestFactory.Until(async () => (await StageAsync(x.ClientId, conv))!.Roles.Count == 1, what: "角色加入");
        // 角色加入之後才同步成員名單
        await TestFactory.Until(async () => (await StageAsync(x.ClientId, conv))!.Humans.Any(h => h.ExternalId == "cn-u-22"), what: "成員同步");
        Assert.Equal(1, await f.DbAsync(db => db.Stages.CountAsync(s => s.ClientId == x.ClientId && s.ChannelConversationId == conv)));
        var s = (await StageAsync(x.ClientId, conv))!;
        Assert.Equal(("週末出遊", "cn-u-21", StageChannel.ChatNow, StagePacing.Human), (s.Name, s.HostExternalId, s.Channel, s.Pacing));
        Assert.Equal([x.A.Id], s.Roles.Select(r => r.RoleId));
        Assert.Contains(s.Humans, h => h.ExternalId == "cn-u-22" && h.Present);

        // 第二個角色帳號也被一般的「加入成員」邀進來
        f.ChatNow.Members[conv] = [.. f.ChatNow.Members[conv], (x.BotB, "陳美玲", false)];
        await Hook(x.ClientId, x.BotA, "MessageCreated", Msg(conv, 21, "小芳", "小芳 邀請 陳美玲 加入群組", kind: "System"));
        await TestFactory.Until(async () => (await StageAsync(x.ClientId, conv))!.Roles.Count == 2, what: "第二個角色加入");

        // 真人說話：角色用自己的帳號回到群組
        f.Ai.Respond = p => FakeAi.For(p, x.A.Name) ? FakeAi.Reply(["好啊，我週六有空"], urgency: 8) : FakeAi.Silent();
        await Hook(x.ClientId, x.BotA, "MessageCreated", Msg(conv, 21, "小芳", "週六去爬山好嗎？"));
        await TestFactory.Until(() => Task.FromResult(f.ChatNow.Messages.Any(m => m.ConversationId == conv)), what: "角色回到群組");
        Assert.Equal((x.BotA, "好啊，我週六有空"), (f.ChatNow.Messages.First(m => m.ConversationId == conv).BotUserId, f.ChatNow.Messages.First(m => m.ConversationId == conv).Content));

        // 被移出群組：角色離開這場
        f.ChatNow.Members[conv] = f.ChatNow.Members[conv].Where(m => m.Id != x.BotB).ToList();
        await Hook(x.ClientId, x.BotA, "MessageCreated", Msg(conv, 21, "小芳", "小芳 將 陳美玲 移出群組", kind: "System"));
        await TestFactory.Until(async () => (await StageAsync(x.ClientId, conv))!.Roles.Count == 1, what: "角色離開");
    }

    [Fact]
    public async Task 私訊角色帳號_自動開一場只有他和對方_角色回私訊()
    {
        var x = await ConnectAsync();
        var conv = Interlocked.Increment(ref _conv);
        f.ChatNow.Conversations[conv] = ("Direct", "小美", 31, "小美");
        f.ChatNow.Members[conv] = [(31, "小美", false), (x.BotB, "陳美玲", false)];
        f.Ai.Respond = p => FakeAi.For(p, x.B.Name) ? FakeAi.Reply(["在喔，怎麼了？"], urgency: 8) : FakeAi.Silent();

        await Hook(x.ClientId, x.BotB, "MessageCreated", Msg(conv, 31, "小美", "在嗎？"));
        await TestFactory.Until(() => Task.FromResult(f.ChatNow.Messages.Any(m => m.ConversationId == conv)), what: "角色回私訊");
        var s = (await StageAsync(x.ClientId, conv))!;
        Assert.Equal(("私訊：小美", "cn-u-31"), (s.Name, s.HostExternalId));
        Assert.Equal([x.B.Id], s.Roles.Select(r => r.RoleId));
        Assert.Equal((x.BotB, "在喔，怎麼了？"), (f.ChatNow.Messages.First(m => m.ConversationId == conv).BotUserId, f.ChatNow.Messages.First(m => m.ConversationId == conv).Content));
        // 角色讀了對方的訊息：ChatNow 顯示已讀
        await TestFactory.Until(() => Task.FromResult(f.ChatNow.Reads.Any(r => r.BotUserId == x.BotB && r.ConversationId == conv && r.MessageId == _msgOf(conv))), what: "已讀");

        // 不認得的對話（ChatNow 查不到）不開場
        await Hook(x.ClientId, x.BotB, "MessageCreated", Msg(conv + 100_000, 31, "小美", "這是哪裡"));
        Assert.Null(await StageAsync(x.ClientId, conv + 100_000));
    }

    [Fact]
    public async Task 回覆時段外不回話也顯示離線_時段開始時回報在線並接著回()
    {
        var x = await ConnectAsync();
        var zone = ReplyHours.Zone(f.Services.GetRequiredService<EngineOptions>().TimeZone);
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
        string Window(int fromHours, int toHours) => local.AddHours(fromHours).ToString("HH:mm") + "-" + local.AddHours(toHours).ToString("HH:mm");
        await f.DbAsync(async db => { (await db.Roles.FirstAsync(r => r.Id == x.A.Id)).ReplyHours = Window(2, 3); return await db.SaveChangesAsync(); });

        var worker = f.Services.GetRequiredService<PresenceWorker>();
        await worker.TickAsync(default);
        Assert.Contains((x.BotA, false), f.ChatNow.Presence);
        Assert.Contains((x.BotB, true), f.ChatNow.Presence);

        var conv = Interlocked.Increment(ref _conv);
        f.ChatNow.Conversations[conv] = ("Direct", "阿凱", 41, "阿凱");
        f.ChatNow.Members[conv] = [(41, "阿凱", false), (x.BotA, "林哲", false)];
        var asked = 0;
        f.Ai.Respond = p => { if (FakeAi.For(p, x.A.Name)) { Interlocked.Increment(ref asked); return FakeAi.Reply(["剛剛在忙，現在可以了"], urgency: 8); } return FakeAi.Silent(); };
        await Hook(x.ClientId, x.BotA, "MessageCreated", Msg(conv, 41, "阿凱", "明天的會議改時間了嗎？"));
        await TestFactory.Until(async () => await StageAsync(x.ClientId, conv) != null, what: "自動開場");
        var stageId = (await StageAsync(x.ClientId, conv))!.Id;
        await Task.Delay(500);
        await f.IdleAsync(stageId);
        Assert.Equal(0, asked);
        Assert.DoesNotContain(f.ChatNow.Messages, m => m.ConversationId == conv);
        // 時段外不讀（不會顯示已讀）
        Assert.DoesNotContain(f.ChatNow.Reads, r => r.ConversationId == conv);
        Assert.False(await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.StageId == stageId && m.Text.Contains("沒有可以發言的角色"))));

        // 時段開始：回報在線，接著回還沒回的話
        await f.DbAsync(async db => { (await db.Roles.FirstAsync(r => r.Id == x.A.Id)).ReplyHours = Window(-1, 1); return await db.SaveChangesAsync(); });
        await worker.TickAsync(default);
        Assert.Equal((x.BotA, true), f.ChatNow.Presence.Last(p => p.BotUserId == x.BotA));
        await TestFactory.Until(() => Task.FromResult(f.ChatNow.Messages.Any(m => m.ConversationId == conv)), what: "時段開始後回覆");
        Assert.Equal("剛剛在忙，現在可以了", f.ChatNow.Messages.First(m => m.ConversationId == conv).Content);

        // 時段結束：回報離線一次，之後時段外不再重複回報
        await f.DbAsync(async db => { (await db.Roles.FirstAsync(r => r.Id == x.A.Id)).ReplyHours = Window(2, 3); return await db.SaveChangesAsync(); });
        await worker.TickAsync(default);
        Assert.Equal((x.BotA, false), f.ChatNow.Presence.Last(p => p.BotUserId == x.BotA));
        var count = f.ChatNow.Presence.Count(p => p.BotUserId == x.BotA);
        await worker.TickAsync(default);
        Assert.Equal(count, f.ChatNow.Presence.Count(p => p.BotUserId == x.BotA));
    }
}
