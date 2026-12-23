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
            // 場次接到外部平台（例如 ChatNow）時，角色的發言與旁白要送出去；從外部來的訊息（有 ExternalId）不用。
            // 代答（Relay）是以使用者自己的帳號發言，只送角色（分身）的話，不送旁白
            if (m.OutboundState == OutboundState.None && !m.HostOnly && m.ExternalId == null && m.Kind is MessageKind.Role or MessageKind.Narration)
            {
                var channel = await db.Stages.Where(x => x.Id == m.StageId).Select(x => x.Channel).FirstOrDefaultAsync(ct);
                if (channel != StageChannel.None && (m.Kind == MessageKind.Role || channel != StageChannel.Relay)) m.OutboundState = OutboundState.Pending;
            }
            if (m.CreatedAt == default) m.CreatedAt = time.GetUtcNow().UtcDateTime;
            db.StageMessages.Add(m);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            gate.Release();
        }
        Pulse(m.StageId);
        if (m.OutboundState == OutboundState.Pending) OutboundQueued?.Invoke(m.StageId);
        return m;
    }

    /// <summary>有發言要送到外部平台（ChannelOutbox 監聽）。</summary>
    public event Action<int>? OutboundQueued;

    /// <summary>這場有新訊息或狀態改變。</summary>
    public void Pulse(int stageId)
    {
        if (_signals.TryRemove(stageId, out var tcs)) tcs.TrySetResult();
    }

    /// <summary>
    /// 這場下一次有變化時完成的工作。要在讀取資料「之前」取得，才不會漏掉讀取與等待之間發生的變化。
    /// </summary>
    public Task Changed(int stageId)
        => _signals.GetOrAdd(stageId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
}
