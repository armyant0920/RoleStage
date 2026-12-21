using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Channels;

/// <summary>ChatNow 群組綁定的場次與在場角色。</summary>
public sealed record CnStageDto(int StageId, string Name, StageStatus Status, List<CnStageRoleDto> Roles);

public sealed record CnStageRoleDto(int RoleId, string Name, string Color, int? BotUserId);

/// <summary>
/// ChatNow 接頭（DESIGN 4.5）：角色機器人的登記、群組與場次的綁定、Webhook 事件的處理、斷線後補齊。
/// ChatNow 只把「誰說了什麼」送進來；角色的設定、交代、獨白都只在 RoleStage 裡。
/// </summary>
public sealed class ChatNowService(RoleStageDb db, StageService stages, Secrets secrets, ChatNowApi api, StageStore store, TimeProvider time,
    ILogger<ChatNowService> log)
{
    public const string HumanPrefix = "cn-u-", OtherBotPrefix = "cn-bot-", MessagePrefix = "cn-msg-";

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public static string HumanId(int userId) => HumanPrefix + userId;
    public static string StageRef(long conversationId) => "chatnow-conv-" + conversationId;

    // ---------------- 連線與角色機器人 ----------------

    public async Task<ApiClient> SetConnectionAsync(int clientId, string? chatNowUrl, CancellationToken ct)
    {
        var url = (chatNowUrl ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https"))
            throw new StageException(400, "invalid_url", "請提供 ChatNow 的網址（http 或 https）");
        var c = await db.ApiClients.FirstAsync(x => x.Id == clientId, ct);
        c.ChatNowUrl = url;
        await db.SaveChangesAsync(ct);
        return c;
    }

    public Task<List<ChatNowBot>> BotsAsync(int clientId, CancellationToken ct)
        => db.ChatNowBots.AsNoTracking().Where(b => b.ClientId == clientId).ToListAsync(ct);

    /// <summary>登記或更新角色在這個 ChatNow 站台的機器人。權杖與密鑰加密存放。</summary>
    public async Task<ChatNowBot> SetBotAsync(int clientId, int roleId, int botUserId, string? token, string? webhookSecret, CancellationToken ct)
    {
        if (!await db.Roles.AnyAsync(r => r.Id == roleId, ct)) throw new StageException(404, "role_not_found", "找不到這個角色");
        if (botUserId <= 0) throw new StageException(400, "bot_required", "需要機器人的使用者編號");
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(webhookSecret))
            throw new StageException(400, "bot_secrets_required", "需要機器人的權杖與 Webhook 密鑰");
        var other = await db.ChatNowBots.FirstOrDefaultAsync(b => b.ClientId == clientId && b.BotUserId == botUserId && b.RoleId != roleId, ct);
        if (other != null) throw new StageException(409, "bot_in_use", "這個機器人已經登記給另一個角色");
        var b = await db.ChatNowBots.FirstOrDefaultAsync(x => x.ClientId == clientId && x.RoleId == roleId, ct);
        if (b == null) { b = new ChatNowBot { ClientId = clientId, RoleId = roleId, CreatedAt = Now }; db.ChatNowBots.Add(b); }
        b.BotUserId = botUserId;
        b.Token = secrets.Protect(token.Trim());
        b.WebhookSecret = secrets.Protect(webhookSecret.Trim());
        b.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return b;
    }

    // ---------------- 群組與場次 ----------------

    private Task<Stage?> FindStageAsync(int clientId, long conversationId, CancellationToken ct)
        => db.Stages.Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).Include(x => x.Documents)
            .FirstOrDefaultAsync(x => x.ClientId == clientId && x.Channel == StageChannel.ChatNow && x.ChannelConversationId == conversationId, ct);

    public async Task<CnStageDto?> GetAsync(int clientId, long conversationId, CancellationToken ct)
    {
        var s = await FindStageAsync(clientId, conversationId, ct);
        if (s == null) return null;
        var bots = await BotsAsync(clientId, ct);
        return new CnStageDto(s.Id, s.Name, s.Status, s.Roles.OrderBy(r => r.Position)
            .Select(r => new CnStageRoleDto(r.RoleId, r.Role.Name, r.Role.Color, bots.FirstOrDefault(b => b.RoleId == r.RoleId)?.BotUserId)).ToList());
    }

    /// <summary>
    /// 角色加入群組：這個群組還沒有場次就建立並綁定（主持人是加入角色的人），再把角色加進場次。
    /// 角色的機器人要先登記，而且 ChatNow 要先把機器人加進群組（成員名單用機器人的權杖讀）。
    /// </summary>
    public async Task<CnStageDto> AddRoleAsync(int clientId, long conversationId, int roleId, string? conversationName, int? hostUserId, string? hostName, CancellationToken ct)
    {
        var bot = await db.ChatNowBots.AsNoTracking().FirstOrDefaultAsync(b => b.ClientId == clientId && b.RoleId == roleId, ct)
            ?? throw new StageException(409, "role_bot_missing", "這個角色還沒有登記 ChatNow 機器人");
        var s = await FindStageAsync(clientId, conversationId, ct);
        if (s == null)
        {
            var name = TextUtil.Clip((conversationName ?? "").Trim(), 100);
            s = await stages.CreateAsync(clientId, name.Length > 0 ? name : "ChatNow 群組 " + conversationId, null, StageRef(conversationId), [], ct);
            s.Channel = StageChannel.ChatNow;
            s.ChannelConversationId = conversationId;
            // 聊天群組裡要像真人：依字數模擬打字，並顯示「正在輸入…」
            s.Pacing = StagePacing.Human;
            await db.SaveChangesAsync(ct);
        }
        else if (s.Status == StageStatus.Ended)
        {
            await stages.SetStatusAsync(s, StageStatus.Open, ct);
        }
        if (hostUserId is int hid)
        {
            await stages.UpsertHumanAsync(s, new HumanInput(HumanId(hid), hostName ?? ""), ct);
            if (s.HostExternalId == null) { s.HostExternalId = HumanId(hid); await stages.SaveAsync(s, ct); }
        }
        if (s.Roles.All(r => r.RoleId != roleId)) await stages.AddRoleAsync(s, roleId, announce: true, ct);
        await SyncMembersAsync(s, bot, ct);
        return (await GetAsync(clientId, conversationId, ct))!;
    }

    public async Task RemoveRoleAsync(int clientId, long conversationId, int roleId, CancellationToken ct)
    {
        var s = await FindStageAsync(clientId, conversationId, ct);
        if (s != null && s.Roles.Any(r => r.RoleId == roleId)) await stages.RemoveRoleAsync(s, roleId, ct);
    }

    private static readonly SemaphoreSlim OpenGate = new(1, 1);

    /// <summary>
    /// 角色帳號所在、但還沒有場次的對話：開一場並綁定。群組的主持人是群組擁有者（沒有就是第一位真人），
    /// 私訊的主持人是對方。其他在群組裡的角色帳號跟著加入。
    /// </summary>
    public async Task<Stage?> AutoOpenAsync(ChatNowBot bot, long conversationId, CancellationToken ct)
    {
        await OpenGate.WaitAsync(ct);
        try
        {
            var s = await FindStageAsync(bot.ClientId, conversationId, ct);
            if (s != null) return s;
            var url = await UrlAsync(bot.ClientId, ct);
            var token = secrets.Unprotect(bot.Token);
            if (url == null || token == null) return null;
            var conv = await api.ConversationAsync(url, token, conversationId, ct);
            if (conv == null) return null;
            var roleBots = (await BotsAsync(bot.ClientId, ct)).Select(b => b.BotUserId).ToHashSet();
            CnUser? host;
            string name;
            if (conv.Type == "Direct")
            {
                host = conv.OtherUser;
                // 和另一個機器人的私訊不開場
                if (host == null || host.IsBot || roleBots.Contains(host.Id)) return null;
                name = "私訊：" + host.DisplayName;
            }
            else
            {
                var members = await api.MembersAsync(url, token, conversationId, ct);
                if (members == null) return null;
                var humans = members.Where(m => !m.User.IsBot && !roleBots.Contains(m.User.Id)).ToList();
                host = (humans.FirstOrDefault(m => m.Role == "Owner") ?? humans.FirstOrDefault())?.User;
                name = conv.Name;
            }
            log.LogInformation("ChatNow 對話 {Conversation} 有角色帳號，自動開場", conversationId);
            await AddRoleAsync(bot.ClientId, conversationId, bot.RoleId, name, host?.Id, host?.DisplayName, ct);
            return await FindStageAsync(bot.ClientId, conversationId, ct);
        }
        finally { OpenGate.Release(); }
    }

    /// <summary>主持人換成這個 ChatNow 使用者，回傳場次（給主持連結用）。</summary>
    public async Task<Stage> HostAsync(int clientId, long conversationId, int userId, string? name, CancellationToken ct)
    {
        var s = await FindStageAsync(clientId, conversationId, ct) ?? throw new StageException(404, "stage_not_found", "這個群組還沒有加入 AI 角色");
        await stages.UpsertHumanAsync(s, new HumanInput(HumanId(userId), name ?? ""), ct);
        s.HostExternalId = HumanId(userId);
        await stages.SaveAsync(s, ct);
        return s;
    }

    /// <summary>
    /// 依 ChatNow 的成員名單更新真人（名字、是否在群組裡）；在群組裡的角色帳號代表的角色加入這場，
    /// 不在群組裡的離開這場（角色的進出以群組成員為準）。
    /// </summary>
    public async Task SyncMembersAsync(Stage s, ChatNowBot via, CancellationToken ct)
    {
        var url = await UrlAsync(s.ClientId!.Value, ct);
        var token = secrets.Unprotect(via.Token);
        if (url == null || token == null) return;
        var members = await api.MembersAsync(url, token, s.ChannelConversationId!.Value, ct);
        if (members == null) return;
        var bots = await BotsAsync(s.ClientId.Value, ct);
        var botIds = bots.Select(b => b.BotUserId).ToHashSet();
        foreach (var m in members.Where(m => !botIds.Contains(m.User.Id)))
        {
            var ext = (m.User.IsBot ? OtherBotPrefix : HumanPrefix) + m.User.Id;
            var h = s.Humans.FirstOrDefault(x => x.ExternalId == ext);
            if (h == null)
            {
                h = await stages.UpsertHumanAsync(s, new HumanInput(ext, m.User.DisplayName), ct);
            }
            else if (h.Name != m.User.DisplayName && m.User.DisplayName.Length > 0)
            {
                h.Name = TextUtil.Clip(m.User.DisplayName, 64);
            }
            // 其他機器人記成不在場：角色不會等它回答
            h.Present = !m.User.IsBot;
        }
        var memberIds = members.Select(m => m.User.Id).ToHashSet();
        foreach (var h in s.Humans.Where(h => h.ExternalId.StartsWith(HumanPrefix, StringComparison.Ordinal) || h.ExternalId.StartsWith(OtherBotPrefix, StringComparison.Ordinal)))
        {
            var id = int.TryParse(h.ExternalId.AsSpan(h.ExternalId.IndexOf('-', 3) + 1), out var v) ? v : 0;
            if (!memberIds.Contains(id)) h.Present = false;
        }
        await stages.SaveAsync(s, ct);
        foreach (var r in s.Roles.ToList())
        {
            var b = bots.FirstOrDefault(x => x.RoleId == r.RoleId);
            if (b != null && !memberIds.Contains(b.BotUserId)) await stages.RemoveRoleAsync(s, r.RoleId, ct);
        }
        foreach (var b in bots.Where(b => memberIds.Contains(b.BotUserId) && s.Roles.All(r => r.RoleId != b.RoleId)))
        {
            await stages.AddRoleAsync(s, b.RoleId, announce: true, ct);
        }
    }

    private async Task<string?> UrlAsync(int clientId, CancellationToken ct)
        => await db.ApiClients.Where(c => c.Id == clientId).Select(c => c.ChatNowUrl).FirstOrDefaultAsync(ct);

    // ---------------- Webhook 事件 ----------------

    /// <summary>驗證過簽章的 Webhook 事件（在背景依序處理）。</summary>
    public async Task HandleEventAsync(int clientId, int botUserId, string eventName, JsonElement data, CancellationToken ct)
    {
        var bot = await db.ChatNowBots.AsNoTracking().FirstOrDefaultAsync(b => b.ClientId == clientId && b.BotUserId == botUserId, ct);
        if (bot == null) return;
        long conv = data.TryGetProperty("conversationId", out var cv) && cv.TryGetInt64(out var c1) ? c1 : 0;
        if (conv == 0) return;
        var s = await FindStageAsync(clientId, conv, ct);
        // 角色帳號被當成一般使用者邀進群組、或有人私訊他：自動開一場
        if (s == null && eventName is "MessageCreated" or "ConversationUpdated") s = await AutoOpenAsync(bot, conv, ct);
        if (s == null) return;
        switch (eventName)
        {
            case "MessageCreated":
                var m = data.Deserialize<CnMessage>(ChatNowApi.Json);
                if (m != null) await IngestAsync(s, m, ct);
                break;
            case "MessageUpdated":
                var u = data.Deserialize<CnMessage>(ChatNowApi.Json);
                if (u != null) await UpdateAsync(s, u, ct);
                break;
            case "ConversationUpdated":
                await SyncMembersAsync(s, bot, ct);
                break;
            case "ConversationRemoved":
                // 這個機器人被移出群組：它代表的角色離開這場
                if (s.Roles.Any(r => r.RoleId == bot.RoleId)) await stages.RemoveRoleAsync(s, bot.RoleId, ct);
                break;
        }
    }

    /// <summary>
    /// 群組裡的一則新訊息。同一則會從每個角色機器人各來一次，以 ChatNow 的訊息編號去重。
    /// 角色機器人自己的發言略過；其他機器人記成不在場的人；系統訊息（有人加入、改名）只更新成員。
    /// </summary>
    public async Task IngestAsync(Stage s, CnMessage m, CancellationToken ct)
    {
        // Webhook 與補齊可能同時處理同一則：同一場依序處理，去重才可靠
        var gate = Gates.GetOrAdd(s.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { await IngestLockedAsync(s, m, ct); }
        finally { gate.Release(); }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim> Gates = new();

    private async Task IngestLockedAsync(Stage s, CnMessage m, CancellationToken ct)
    {
        if (m.Id > s.ChannelCursor)
        {
            s.ChannelCursor = m.Id;
            await db.Stages.Where(x => x.Id == s.Id && x.ChannelCursor < m.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.ChannelCursor, m.Id), ct);
        }
        if (m.Deleted || s.Status != StageStatus.Open) return;
        var bots = await BotsAsync(s.ClientId!.Value, ct);
        if (m.Kind == "System")
        {
            var any = bots.FirstOrDefault(b => s.Roles.Any(r => r.RoleId == b.RoleId));
            if (any != null) await SyncMembersAsync(s, any, ct);
            return;
        }
        if (bots.Any(b => b.BotUserId == m.SenderId)) return;
        var text = (m.Content ?? "").Trim();
        var files = (m.Attachments ?? []).Select(a => "（附件：" + a.Name + "）").ToList();
        if (files.Count > 0) text = (text + "\n" + string.Join("\n", files)).Trim();
        if (text.Length == 0) return;
        var isBot = s.Humans.Any(h => h.ExternalId == OtherBotPrefix + m.SenderId);
        var ext = (isBot ? OtherBotPrefix : HumanPrefix) + m.SenderId;
        var (msg, created) = await stages.PostHumanAsync(s, new HumanInput(ext, m.SenderName), text, MessagePrefix + m.Id, ct);
        if (created && isBot)
        {
            var h = s.Humans.First(x => x.ExternalId == ext);
            h.Present = false;
            await db.SaveChangesAsync(ct);
        }
        log.LogDebug("ChatNow 訊息 {Id} 寫入場次 {Stage}（新：{Created}）", m.Id, s.Id, created);
        _ = msg;
    }

    /// <summary>訊息被收回或編輯。</summary>
    private async Task UpdateAsync(Stage s, CnMessage m, CancellationToken ct)
    {
        var ext = MessagePrefix + m.Id;
        var row = await db.StageMessages.FirstOrDefaultAsync(x => x.StageId == s.Id && x.ExternalId == ext, ct);
        if (row == null || row.Kind != MessageKind.Human || row.RetractedAt != null) return;
        if (m.Deleted) { await stages.RetractAsync(s.Id, row, ct); return; }
        var text = (m.Content ?? "").Trim();
        if (text.Length > 0 && text != row.Text)
        {
            row.Text = TextUtil.Clip(text, 4000);
            await db.SaveChangesAsync(ct);
            store.Pulse(s.Id);
        }
    }

    /// <summary>補齊：用場上任一個角色的機器人，取 ChannelCursor 之後的訊息。Webhook 在 ChatNow 重新啟動時可能遺失。</summary>
    public async Task CatchUpAsync(int stageId, CancellationToken ct)
    {
        var s = await db.Stages.Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).Include(x => x.Documents).FirstOrDefaultAsync(x => x.Id == stageId, ct);
        if (s?.ClientId == null || s.Channel != StageChannel.ChatNow || s.Status != StageStatus.Open || s.ChannelConversationId == null) return;
        var url = await UrlAsync(s.ClientId.Value, ct);
        if (url == null) return;
        var bots = (await BotsAsync(s.ClientId.Value, ct)).Where(b => s.Roles.Any(r => r.RoleId == b.RoleId)).ToList();
        foreach (var b in bots)
        {
            var token = secrets.Unprotect(b.Token);
            if (token == null) continue;
            for (var i = 0; i < 20; i++)
            {
                var page = await api.MessagesAfterAsync(url, token, s.ChannelConversationId.Value, s.ChannelCursor, ct);
                if (page == null) break;
                foreach (var m in page.Items) await IngestAsync(s, m, ct);
                if (!page.HasMore) return;
            }
            return;
        }
    }
}
