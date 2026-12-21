using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Channels;

/// <summary>
/// 角色帳號的在線狀態與回覆時段：每分鐘（Engine:PresenceSeconds）向 ChatNow 回報時段內的角色在線（ChatNow 維持 3 分鐘，RoleStage 停了就自動離線），
/// 時段結束時回報離線；時段開始時，角色所在的場次如果最後一則是真人說的話，就讓角色接著回。
/// </summary>
public sealed class PresenceWorker(
    IServiceScopeFactory scopes,
    ChatNowApi api,
    StageEngine engine,
    EngineOptions opt,
    TimeProvider time,
    ILogger<PresenceWorker> log) : BackgroundService
{
    /// <summary>上一次每個機器人（用戶端、機器人）是否在時段內。</summary>
    private readonly Dictionary<(int ClientId, int BotUserId), bool> _last = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (opt.PresenceSeconds <= 0) return;
        // 等程式啟動完（資料庫就緒）再開始
        await Task.Delay(TimeSpan.FromSeconds(3), time, stop).ContinueWith(_ => { }, TaskScheduler.Default);
        while (!stop.IsCancellationRequested)
        {
            try { await TickAsync(stop); }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning(e, "回報角色在線狀態失敗"); }
            try { await Task.Delay(TimeSpan.FromSeconds(opt.PresenceSeconds), time, stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>檢查一次（測試直接呼叫）。</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await TickLockedAsync(ct); }
        finally { _gate.Release(); }
    }

    private async Task TickLockedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var secrets = scope.ServiceProvider.GetRequiredService<Secrets>();
        var bots = await db.ChatNowBots.AsNoTracking()
            .Join(db.ApiClients.Where(c => c.ChatNowUrl != null), b => b.ClientId, c => c.Id, (b, c) => new { b.ClientId, b.RoleId, b.BotUserId, b.Token, Url = c.ChatNowUrl! })
            .Join(db.Roles, b => b.RoleId, r => r.Id, (b, r) => new { b.ClientId, b.RoleId, b.BotUserId, b.Token, b.Url, r.ReplyHours })
            .ToListAsync(ct);
        var zone = ReplyHours.Zone(opt.TimeZone);
        var now = time.GetUtcNow().UtcDateTime;
        var opened = new List<(int ClientId, int RoleId)>();
        foreach (var b in bots)
        {
            var open = ReplyHours.IsOpen(b.ReplyHours, now, zone);
            var key = (b.ClientId, b.BotUserId);
            var had = _last.TryGetValue(key, out var was);
            _last[key] = open;
            if (had && was == open && !open) continue;
            var token = secrets.Unprotect(b.Token);
            if (token != null) await api.PresenceAsync(b.Url, token, open, ct);
            if (open && had && !was) opened.Add((b.ClientId, b.RoleId));
        }
        foreach (var (clientId, roleId) in opened)
        {
            var stageIds = await db.Stages.AsNoTracking()
                .Where(s => s.ClientId == clientId && s.Channel != StageChannel.None && s.Status == StageStatus.Open && s.Roles.Any(r => r.RoleId == roleId))
                .Select(s => s.Id).ToListAsync(ct);
            foreach (var id in stageIds)
            {
                var last = await db.StageMessages.AsNoTracking()
                    .Where(m => m.StageId == id && !m.HostOnly && m.Kind != MessageKind.System)
                    .OrderByDescending(m => m.Seq).Select(m => (MessageKind?)m.Kind).FirstOrDefaultAsync(ct);
                if (last == MessageKind.Human)
                {
                    log.LogInformation("角色 {Role} 的回覆時段開始，場次 {Stage} 接著回", roleId, id);
                    engine.Wake(id);
                }
            }
        }
    }
}
