using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Engine;

/// <summary>
/// 寫入訊息（同一場依序編號）並通知等待中的讀取者。只支援單一伺服器執行個體。
/// </summary>
public sealed class StageStore(TimeProvider time)
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _signals = new();

    public async Task<StageMessage> AddMessageAsync(RoleStageDb db, StageMessage m, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(m.StageId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var max = await db.StageMessages.Where(x => x.StageId == m.StageId).MaxAsync(x => (int?)x.Seq, ct) ?? 0;
            m.Seq = max + 1;
            if (m.CreatedAt == default) m.CreatedAt = time.GetUtcNow().UtcDateTime;
            db.StageMessages.Add(m);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            gate.Release();
        }
        Pulse(m.StageId);
        return m;
    }

    /// <summary>這場有新訊息或狀態改變。</summary>
    public void Pulse(int stageId)
    {
        if (_signals.TryRemove(stageId, out var tcs)) tcs.TrySetResult();
    }

    /// <summary>等到這場有變化或逾時。</summary>
    public Task WaitAsync(int stageId, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = _signals.GetOrAdd(stageId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        return Task.WhenAny(tcs.Task, Task.Delay(timeout, time, ct));
    }
}
