using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

/// <summary>
/// 自動累積記憶：接到聊天群組的場次，對話安靜一段時間（Engine:AutoMemoryQuietMinutes，預設 30 分鐘）、
/// 而且上次寫記憶之後有足夠的新對話（Engine:AutoMemoryMinMessages 則，至少一則是真人說的）時，
/// 開了「自動累積記憶」的角色把這段對話寫進記憶。每隔 Engine:AutoMemorySeconds 檢查一次。
/// 失敗的一小時內不再試。
/// </summary>
public sealed class AutoMemoryWorker(
    IServiceScopeFactory scopes,
    MeetingService meeting,
    EngineOptions opt,
    TimeProvider time,
    ILogger<AutoMemoryWorker> log) : BackgroundService
{
    private readonly Dictionary<(int StageId, int RoleId), DateTime> _failedAt = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (opt.AutoMemorySeconds <= 0) return;
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(opt.AutoMemorySeconds), time, stop); }
            catch (OperationCanceledException) { break; }
            try { await TickAsync(stop); }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning(e, "自動累積記憶失敗"); }
        }
    }

    /// <summary>檢查一次並寫入（測試直接呼叫）。傳回寫了幾個角色。</summary>
    public async Task<int> TickAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await TickLockedAsync(ct); }
        finally { _gate.Release(); }
    }

    private async Task<int> TickLockedAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var quietBefore = now.AddMinutes(-opt.AutoMemoryQuietMinutes);
        List<(int StageId, int RoleId, int From)> due = [];
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
            var candidates = await db.StageRoles.AsNoTracking()
                .Where(x => x.Role.AutoMemory && db.Stages.Any(s => s.Id == x.StageId && s.Channel != StageChannel.None && s.Status == StageStatus.Open)
                    // 代答的對話勾了「不寫進記憶」：略過
                    && !db.RelayConversations.Any(c => c.StageId == x.StageId && c.NoMemory))
                .Select(x => new { x.StageId, x.RoleId, x.MemorySeq })
                .ToListAsync(ct);
            foreach (var c in candidates)
            {
                if (_failedAt.TryGetValue((c.StageId, c.RoleId), out var f) && now - f < TimeSpan.FromHours(1)) continue;
                var fresh = db.StageMessages.Where(m => m.StageId == c.StageId && m.Seq > c.MemorySeq && m.Kind != MessageKind.System && !m.HostOnly && m.RetractedAt == null);
                if (await fresh.CountAsync(ct) < opt.AutoMemoryMinMessages) continue;
                if (!await fresh.AnyAsync(m => m.Kind == MessageKind.Human, ct)) continue;
                // 最後一則（含系統訊息以外的任何公開發言）要已經安靜一段時間
                if (await fresh.MaxAsync(m => m.CreatedAt, ct) > quietBefore) continue;
                due.Add((c.StageId, c.RoleId, c.MemorySeq));
            }
        }
        var written = 0;
        foreach (var (stageId, roleId, from) in due)
        {
            var err = await meeting.AutoMemoryAsync(stageId, roleId, from, ct);
            if (err == null)
            {
                written++;
                _failedAt.Remove((stageId, roleId));
                log.LogInformation("角色 {Role} 把場次 {Stage} 的對話寫進記憶", roleId, stageId);
            }
            else
            {
                _failedAt[(stageId, roleId)] = now;
                log.LogWarning("角色 {Role} 在場次 {Stage} 自動累積記憶失敗：{Error}", roleId, stageId, err);
            }
        }
        return written;
    }
}
