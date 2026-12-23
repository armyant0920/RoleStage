using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Channels;

/// <summary>送出一則發言的結果：成功時有外部平台的訊息編號；Retry 表示稍後再試；否則是永久失敗。</summary>
public sealed record ChannelSendResult(string? ExternalId, bool Retry, TimeSpan? RetryAfter, string? Error);

/// <summary>
/// 外部聊天平台（通道）。RoleStage 的引擎只認得「有人說了一句話」與「某個角色要說一句話」，
/// 每個平台各自實作怎麼把角色的發言送出去；收進來的事件由各平台自己的接收端轉成 StageService 的呼叫。
/// </summary>
public interface IStageChannel
{
    StageChannel Kind { get; }
    Task<ChannelSendResult> SendAsync(Stage s, StageMessage m, CancellationToken ct);
    /// <summary>讓平台顯示這個角色「正在輸入…」（失敗就算了，不影響發言）。</summary>
    Task TypingAsync(int stageId, int roleId, CancellationToken ct);
    /// <summary>這個角色讀到了目前為止的訊息：讓平台顯示「已讀」（失敗就算了）。</summary>
    Task ReadAsync(int stageId, int roleId, CancellationToken ct);
}

/// <summary>以角色的 ChatNow 機器人發言。旁白由場上第一個角色的機器人送出，前面加「【旁白】」。</summary>
public sealed class ChatNowChannel(RoleStageDb db, Secrets secrets, ChatNowApi api) : IStageChannel
{
    public StageChannel Kind => StageChannel.ChatNow;

    public async Task<ChannelSendResult> SendAsync(Stage s, StageMessage m, CancellationToken ct)
    {
        if (s.ClientId == null || s.ChannelConversationId == null) return new(null, false, null, "場次沒有綁定 ChatNow 群組");
        var url = await db.ApiClients.Where(c => c.Id == s.ClientId).Select(c => c.ChatNowUrl).FirstOrDefaultAsync(ct);
        if (url == null) return new(null, false, null, "還沒有設定 ChatNow 的網址");
        int? roleId = m.Kind == MessageKind.Role ? m.RoleId : s.Roles.OrderBy(r => r.Position).Select(r => (int?)r.RoleId).FirstOrDefault();
        if (roleId == null) return new(null, false, null, "沒有角色可以代為送出旁白");
        var bot = await db.ChatNowBots.AsNoTracking().FirstOrDefaultAsync(b => b.ClientId == s.ClientId && b.RoleId == roleId, ct);
        if (bot == null) return new(null, false, null, "這個角色沒有 ChatNow 機器人");
        var token = secrets.Unprotect(bot.Token);
        if (token == null) return new(null, false, null, "角色帳號的權杖無法解密（" + Secrets.UnreadableHelp + "）。請到 ChatNow 的「系統管理 → AI 角色」，對這個角色按「建立帳號」並輸入原本的帳號名稱，會沿用原帳號並重新產生權杖");
        var text = m.Kind == MessageKind.Narration ? "【旁白】" + m.Text : m.Text;
        // 發言裡提到「@名字」的真人，用 ChatNow 的提及通知他
        var mentions = s.Humans.Where(h => h.ExternalId.StartsWith(ChatNowService.HumanPrefix, StringComparison.Ordinal) && h.Name.Length > 0
                && Regex.IsMatch(text, "@" + Regex.Escape(h.Name)))
            .Select(h => int.TryParse(h.ExternalId.AsSpan(ChatNowService.HumanPrefix.Length), out var v) ? v : 0).Where(v => v > 0).ToList();
        var r = await api.SendAsync(url, token, s.ChannelConversationId.Value, TextUtil.Clip(text, 4000), "rs-" + s.Id + "-" + m.Seq, mentions, ct);
        return new(r.MessageId is long id ? ChatNowService.MessagePrefix + id : null, r.Retry, r.RetryAfter, r.Error);
    }

    public async Task TypingAsync(int stageId, int roleId, CancellationToken ct)
    {
        var st = await db.Stages.AsNoTracking().Where(x => x.Id == stageId).Select(x => new { x.ClientId, x.ChannelConversationId }).FirstOrDefaultAsync(ct);
        if (st?.ClientId == null || st.ChannelConversationId == null) return;
        var url = await db.ApiClients.Where(c => c.Id == st.ClientId).Select(c => c.ChatNowUrl).FirstOrDefaultAsync(ct);
        var bot = await db.ChatNowBots.AsNoTracking().FirstOrDefaultAsync(b => b.ClientId == st.ClientId && b.RoleId == roleId, ct);
        var token = bot == null ? null : secrets.Unprotect(bot.Token);
        if (url != null && token != null) await api.TypingAsync(url, token, st.ChannelConversationId.Value, ct);
    }

    public async Task ReadAsync(int stageId, int roleId, CancellationToken ct)
    {
        var st = await db.Stages.AsNoTracking().Where(x => x.Id == stageId).Select(x => new { x.ClientId, x.ChannelConversationId, x.ChannelCursor }).FirstOrDefaultAsync(ct);
        if (st?.ClientId == null || st.ChannelConversationId == null || st.ChannelCursor <= 0) return;
        var url = await db.ApiClients.Where(c => c.Id == st.ClientId).Select(c => c.ChatNowUrl).FirstOrDefaultAsync(ct);
        var bot = await db.ChatNowBots.AsNoTracking().FirstOrDefaultAsync(b => b.ClientId == st.ClientId && b.RoleId == roleId, ct);
        var token = bot == null ? null : secrets.Unprotect(bot.Token);
        if (url != null && token != null) await api.ReadAsync(url, token, st.ChannelConversationId.Value, st.ChannelCursor, ct);
    }
}

/// <summary>收到的 Webhook 事件（驗過簽章），排隊依序處理。</summary>
public sealed record InboundEvent(int ClientId, int BotUserId, string Event, JsonElement Data);

/// <summary>
/// 通道的背景工作：
/// <list type="bullet">
/// <item>依序把每場待送的發言送到外部平台（同一場照順序；暫時失敗稍後重試，永久失敗記下原因）。</item>
/// <item>依序處理收到的 Webhook 事件，Webhook 端可以馬上回應。</item>
/// <item>啟動時與每隔幾分鐘補齊外部平台上錯過的訊息。</item>
/// </list>
/// 只支援單一伺服器執行個體（和 StageStore 相同）。
/// </summary>
public sealed class ChannelWorker(IServiceScopeFactory scopes, StageStore store, ILogger<ChannelWorker> log) : BackgroundService
{
    private readonly Channel<int> _out = Channel.CreateUnbounded<int>();
    private readonly Channel<InboundEvent> _in = Channel.CreateUnbounded<InboundEvent>();
    public static readonly TimeSpan CatchUpEvery = TimeSpan.FromMinutes(3);

    public void Enqueue(InboundEvent e) => _in.Writer.TryWrite(e);

    public void Kick(int stageId) => _out.Writer.TryWrite(stageId);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        store.OutboundQueued += Kick;
        try
        {
            await Task.Yield();
            // 啟動時：重送上次沒送完的發言
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
                foreach (var id in await db.StageMessages.Where(m => m.OutboundState == OutboundState.Pending).Select(m => m.StageId).Distinct().ToListAsync(stop)) Kick(id);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "讀取待送發言失敗（資料庫可能還沒準備好）"); }
            await Task.WhenAll(OutLoop(stop), InLoop(stop), CatchUpLoop(stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            store.OutboundQueued -= Kick;
        }
    }

    private async Task OutLoop(CancellationToken stop)
    {
        await foreach (var stageId in _out.Reader.ReadAllAsync(stop))
        {
            try { await SendPendingAsync(stageId, stop); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "場次 {Stage} 的發言送出失敗", stageId); }
        }
    }

    /// <summary>這場待送的發言依序送出。遇到暫時失敗就停下，稍後整場重試，才不會亂了順序。</summary>
    private async Task SendPendingAsync(int stageId, CancellationToken stop)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var s = await db.Stages.Include(x => x.Roles).Include(x => x.Humans).FirstOrDefaultAsync(x => x.Id == stageId, stop);
        // 代答的回覆由瀏覽器擴充功能來取（GET /api/relay/outbox），不從這裡送
        if (s == null || s.Channel == StageChannel.Relay) return;
        var channel = scope.ServiceProvider.GetServices<IStageChannel>().FirstOrDefault(c => c.Kind == s.Channel);
        var pending = await db.StageMessages.Where(m => m.StageId == stageId && m.OutboundState == OutboundState.Pending).OrderBy(m => m.Seq).ToListAsync(stop);
        foreach (var m in pending)
        {
            if (channel == null || m.RetractedAt != null)
            {
                m.OutboundState = OutboundState.Failed;
                m.OutboundError = channel == null ? "場次沒有接到外部平台" : "已收回，沒有送出";
                await db.SaveChangesAsync(stop);
                continue;
            }
            var r = await channel.SendAsync(s, m, stop);
            if (r.Retry)
            {
                m.OutboundError = TextUtil.Clip(r.Error ?? "暫時無法送出", 300);
                await db.SaveChangesAsync(stop);
                var wait = r.RetryAfter ?? TimeSpan.FromSeconds(10);
                _ = Task.Delay(wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : wait, stop)
                    .ContinueWith(_ => Kick(stageId), TaskScheduler.Default);
                return;
            }
            m.OutboundState = r.ExternalId != null ? OutboundState.Sent : OutboundState.Failed;
            if (r.ExternalId != null) m.ExternalId = r.ExternalId;
            m.OutboundError = r.ExternalId != null ? null : TextUtil.Clip(r.Error ?? "送出失敗", 300);
            await db.SaveChangesAsync(stop);
            if (m.OutboundState == OutboundState.Failed)
            {
                log.LogWarning("場次 {Stage} 第 {Seq} 則沒有送出：{Error}", stageId, m.Seq, m.OutboundError);
                // 主持人看得到哪一則沒送到外部平台、為什麼
                await store.AddMessageAsync(db, new StageMessage
                {
                    StageId = stageId, Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統",
                    Text = TextUtil.Clip(m.SpeakerName + " 的發言沒有送到聊天群組：" + m.OutboundError, 500),
                }, stop);
            }
        }
    }

    private async Task InLoop(CancellationToken stop)
    {
        await foreach (var e in _in.Reader.ReadAllAsync(stop))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ChatNowService>().HandleEventAsync(e.ClientId, e.BotUserId, e.Event, e.Data, stop);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "處理 ChatNow 事件 {Event} 失敗", e.Event); }
        }
    }

    private async Task CatchUpLoop(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
                var ids = await db.Stages.Where(x => x.Channel == StageChannel.ChatNow && x.Status == StageStatus.Open).Select(x => x.Id).ToListAsync(stop);
                var svc = scope.ServiceProvider.GetRequiredService<ChatNowService>();
                foreach (var id in ids) await svc.CatchUpAsync(id, stop);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "補齊 ChatNow 訊息失敗"); }
            await Task.Delay(CatchUpEvery, stop);
        }
    }
}
