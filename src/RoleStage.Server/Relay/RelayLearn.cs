using System.Text;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Relay;

/// <summary>
/// 從代答存下的訊息學習：整理成對話紀錄交給「匯入對話」的分析。
/// 分身代答的話（AI 寫的，不論是不是你按了送出）不算你說的，一律不拿來學，免得把不代表你的話學成你的人格或記憶；
/// 你自己在 Team+ 打的、在主持頁代替分身打的，才算你說的。
/// 背景準備（<see cref="PrepareAsync"/>）只產生建議，要使用者在確認畫面決定後才寫入角色。
/// </summary>
public sealed class RelayLearn(RoleStageDb db, ConversationImport conv, RoleLibrary lib, EngineOptions opt, TimeProvider time)
{
    /// <summary>每個對話最多帶最近幾則。</summary>
    public const int PerConversation = 300;
    /// <summary>對話紀錄最多幾個字（和「匯入對話」相同）。</summary>
    public const int MaxChars = 200_000;

    /// <summary>可以拿來學的訊息：別人說的、你自己打的；不含分身代答的、只給主持人看的、收回的。</summary>
    public IQueryable<StageMessage> Material(int stageId) => db.StageMessages.AsNoTracking()
        .Where(m => m.StageId == stageId && !m.HostOnly && m.RetractedAt == null
            && (m.Kind == MessageKind.Human || (m.Kind == MessageKind.Role && (m.Puppet || m.OutboundState == OutboundState.None))));

    /// <summary>分身代答的話（AI 寫的）。</summary>
    public static bool AiWritten(StageMessage m) => m.Kind == MessageKind.Role && !m.Puppet && m.OutboundState != OutboundState.None;

    /// <summary>
    /// 對話紀錄裡你的名字：你在 Team+ 的名字；分身還沒有這個別名時加上去，分析出來的你才會對到分身。
    /// </summary>
    public async Task<string> MeLabelAsync(RelayProfile p, CancellationToken ct)
    {
        var personaName = p.RoleId is int rid ? await db.Roles.Where(r => r.Id == rid).Select(r => r.Name).FirstOrDefaultAsync(ct) : null;
        if (p.MeName.Length == 0) return personaName ?? "我";
        if (p.RoleId is int id)
        {
            var persona = await db.Roles.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (persona != null && persona.Name != p.MeName && !persona.AliasList().Contains(p.MeName))
            {
                persona.Aliases = string.Join("\n", persona.AliasList().Append(p.MeName));
                await lib.SaveAsync(persona, ct);
            }
        }
        return p.MeName;
    }

    /// <summary>一個對話的一段訊息寫成對話紀錄。</summary>
    public static void Append(StringBuilder sb, RelayConversation c, IEnumerable<StageMessage> msgs, string me)
    {
        sb.Append("【Team+ ").Append(c.IsGroup ? "群組" : "私訊").Append('：').Append(c.Name).Append("】\n");
        foreach (var m in msgs) sb.Append(m.Kind == MessageKind.Role ? me : m.SpeakerName).Append('：').Append(m.Text.Replace("\n", " ")).Append('\n');
        sb.Append('\n');
    }

    public static string Clip(string text) => text.Length > MaxChars ? text[^MaxChars..] : text;

    /// <summary>
    /// 背景準備一次學習建議：還有沒處理的建議、關掉背景學習、新訊息不夠多時不做（force：使用者按「現在準備一次」，有新訊息就做）。
    /// 分析成功才把各對話的進度往後移；傳回新的建議（沒做時傳回 null）。
    /// </summary>
    public async Task<RelaySuggestion?> PrepareAsync(int clientId, CancellationToken ct, bool force = false)
    {
        var p = await db.RelayProfiles.FirstOrDefaultAsync(x => x.ClientId == clientId, ct);
        if (p == null || (p.LearnOff && !force)) return null;
        if (await db.RelaySuggestions.AnyAsync(s => s.ClientId == clientId && s.Status == RelaySuggestionStatus.New, ct)) return null;
        var convs = await db.RelayConversations.Where(c => c.ClientId == clientId && c.StageId != null && !c.NoMemory
            && (c.Mode == RelayMode.ReadOnly || c.Mode == RelayMode.Draft || c.Mode == RelayMode.Auto)).ToListAsync(ct);
        var picked = new List<(RelayConversation C, List<StageMessage> Msgs)>();
        foreach (var c in convs)
        {
            var msgs = (await Material(c.StageId!.Value).Where(m => m.Seq > c.LearnedSeq).OrderByDescending(m => m.Seq).Take(PerConversation).ToListAsync(ct))
                .OrderBy(m => m.Seq).ToList();
            if (msgs.Count > 0) picked.Add((c, msgs));
        }
        var total = picked.Sum(x => x.Msgs.Count);
        if (total < (force ? 1 : Math.Max(1, opt.RelayLearnMinMessages))) return null;
        var me = await MeLabelAsync(p, ct);
        var sb = new StringBuilder();
        foreach (var (c, msgs) in picked.OrderByDescending(x => x.Msgs.Count)) Append(sb, c, msgs, me);
        var text = Clip(sb.ToString());
        var (raw, err, logId) = await conv.AnalyzeAsync(text, ct);
        if (err != null || raw == null) throw new StageException(502, "learn_failed", "背景學習的分析失敗：" + err);
        var names = (TextUtil.ParseJson(raw)?["roles"] as System.Text.Json.Nodes.JsonArray ?? [])
            .Select(r => TextUtil.Flat(r?["name"]).Trim()).Where(n => n.Length > 0).Distinct().Take(12).ToList();
        var s = new RelaySuggestion
        {
            ClientId = clientId, Text = text, Raw = raw, LogId = logId, CreatedAt = time.GetUtcNow().UtcDateTime,
            Summary = TextUtil.Clip(string.Join("、", picked.Select(x => x.C.Name + " " + x.Msgs.Count + " 則")) + (names.Count > 0 ? "；分析出：" + string.Join("、", names) : ""), 500),
        };
        db.RelaySuggestions.Add(s);
        foreach (var (c, msgs) in picked) c.LearnedSeq = msgs.Max(m => m.Seq);
        await db.SaveChangesAsync(ct);
        return s;
    }
}

/// <summary>
/// 背景學習：每隔 Engine:RelayLearnMinutes 分鐘（預設 60，0 表示不做）替每個代答的使用者準備學習建議。
/// 失敗時記在記錄檔，下次再試。
/// </summary>
public sealed class RelayLearnWorker(IServiceScopeFactory scopes, EngineOptions opt, TimeProvider time, ILogger<RelayLearnWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (opt.RelayLearnMinutes <= 0) return;
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(opt.RelayLearnMinutes), time, stop); }
            catch (OperationCanceledException) { break; }
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
            var learn = scope.ServiceProvider.GetRequiredService<RelayLearn>();
            foreach (var id in await db.RelayProfiles.AsNoTracking().Where(p => !p.LearnOff).Select(p => p.ClientId).ToListAsync(stop))
            {
                try
                {
                    if (await learn.PrepareAsync(id, stop) is { } s) log.LogInformation("準備好學習建議 {Id}", s.Id);
                }
                catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning(e, "背景學習失敗"); }
            }
        }
    }
}
