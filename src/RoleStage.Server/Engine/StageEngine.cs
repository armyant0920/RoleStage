using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;

namespace RoleStage.Server.Engine;

public sealed class EngineOptions
{
    /// <summary>多則訊息之間、輪與輪之間像真人一樣稍微停頓。測試時關掉。</summary>
    public bool Pacing { get; set; } = true;
    /// <summary>同時問幾個角色（成品是 3）。</summary>
    public int Parallel { get; set; } = 3;
    /// <summary>角色回覆時段用的時區（例如 Asia/Taipei）；空白或找不到時用伺服器的時區。</summary>
    public string TimeZone { get; set; } = "";
    /// <summary>每隔幾秒回報角色帳號的在線狀態、檢查回覆時段；0 表示不自動檢查（測試用）。</summary>
    public int PresenceSeconds { get; set; } = 60;
    /// <summary>每隔幾秒檢查要不要自動累積記憶；0 表示不自動檢查（測試用）。</summary>
    public int AutoMemorySeconds { get; set; } = 300;
    /// <summary>對話安靜多久（分鐘）之後才自動累積記憶。</summary>
    public int AutoMemoryQuietMinutes { get; set; } = 30;
    /// <summary>上次寫記憶之後至少有幾則新對話才寫。</summary>
    public int AutoMemoryMinMessages { get; set; } = 6;
    /// <summary>代答的背景學習每隔幾分鐘檢查一次；0 表示不做（測試用）。</summary>
    public int RelayLearnMinutes { get; set; } = 60;
    /// <summary>累積幾則新訊息（不含分身代答的）才準備一次學習建議。</summary>
    public int RelayLearnMinMessages { get; set; } = 30;
    /// <summary>排程發文每隔幾秒檢查一次；0 表示不做（測試用）。</summary>
    public int SocialScheduleSeconds { get; set; } = 60;
    /// <summary>資料維護（依保留期限清理、每天自動備份）每隔幾分鐘做一次；0 表示不做（測試用）。</summary>
    public int MaintenanceMinutes { get; set; } = 60;
}

/// <summary>每場的執行期狀態（成品的 RS(r)）。伺服器重啟後歸零。</summary>
public sealed class StageRuntime
{
    public readonly object Sync = new();
    public bool Busy, Again, Paused, Judging, Recapping, WaitingHuman;
    public int AiTurns;
    public int ExtSeen;
    public long? UfFor;
    public readonly Dictionary<int, int> Quiet = [];
    public readonly Dictionary<int, bool> Skip = [];
    public readonly HashSet<int> Thinking = [];
    public List<int> Hands = [];
    public string? LastError;
    /// <summary>旁觀的場次：每個角色最近一次是否覺得可以告一段落。</summary>
    public readonly Dictionary<int, bool> Wrap = [];
    /// <summary>上次因為大家都覺得可以告一段落而停下時的公開訊息數（同一處只停一次）。</summary>
    public int WrapStop = -1;
    /// <summary>真人最近一次正在輸入的時間（成品的 hostTyping）。</summary>
    public DateTime TypingAt;
}

public sealed record GoalStateDto(bool Done, int Progress, List<string> Handled, List<string> Missing, string Reason, int At, DateTime T);

/// <summary>
/// 會議引擎：輪流發言、點名、目標判定、前情提要。行為照成品的 runFloor、nudge、checkGoal、maybeRecap 移植，
/// 改成多位真人與伺服器執行。
/// </summary>
public sealed class StageEngine(
    IServiceScopeFactory scopes,
    AiService ai,
    StageStore store,
    TimeProvider time,
    EngineOptions opt,
    IHostApplicationLifetime life,
    ILogger<StageEngine> log)
{
    private readonly ConcurrentDictionary<int, StageRuntime> _rt = new();

    public StageRuntime State(int stageId) => _rt.GetOrAdd(stageId, _ => new StageRuntime());

    /// <summary>發言習慣加上在某個平台的習慣。</summary>
    public static string PlatformStyle(string style, string platform, string habit)
        => (style.Trim().Length > 0 ? style.TrimEnd() + "\n" : "") + "在 " + platform + " 上：" + habit.Trim();

    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private CancellationToken Stopping => life.ApplicationStopping;

    private async Task<StageSnapshot?> SnapAsync(int stageId)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var s = await StageSnapshot.LoadAsync(db, stageId, Now, Stopping);
        if (s == null) return null;
        s.Hands = State(stageId).Hands.ToList();
        // 代答：對話的規則（模式、暫停、時段、關鍵字、只在被 @ 時）不允許時，分身不在
        if (s.Channel == StageChannel.Relay)
        {
            var conv = await db.RelayConversations.AsNoTracking().FirstOrDefaultAsync(x => x.StageId == stageId, Stopping);
            var profile = conv == null ? null : await db.RelayProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.ClientId == conv.ClientId, Stopping);
            var lastHuman = s.Messages.LastOrDefault(m => m.IsHuman && !m.Retracted)?.Text;
            if (conv == null || profile == null || !RoleStage.Server.Relay.RelayService.Allows(conv, profile, lastHuman, Now, ReplyHours.Zone(opt.TimeZone)))
                s.Roles = s.Roles.Select(r => r with { Away = true }).ToList();
            // 角色在這個平台的習慣：加在發言習慣後面（只有角色自己看得到，和發言習慣一樣）
            if (conv != null)
            {
                var ids = s.Roles.Select(r => r.Id).ToList();
                var habits = await db.RolePlatformHabits.AsNoTracking().Where(h => ids.Contains(h.RoleId) && h.Platform == conv.Platform)
                    .ToDictionaryAsync(h => h.RoleId, h => h.Text, Stopping);
                if (habits.Count > 0)
                {
                    var pname = RoleStage.Server.Platforms.PlatformCatalog.NameOf(conv.Platform);
                    s.Roles = s.Roles.Select(r => habits.TryGetValue(r.Id, out var h) ? r with { Style = PlatformStyle(r.Style, pname, h) } : r).ToList();
                }
            }
        }
        // 接到聊天群組的場次：回覆時段外的角色不在（不問他、不等他）
        if (s.Channel != StageChannel.None && s.Roles.Any(r => r.Hours.Length > 0))
        {
            var zone = ReplyHours.Zone(opt.TimeZone);
            s.Roles = s.Roles.Select(r => r.Hours.Length > 0 && !ReplyHours.IsOpen(r.Hours, Now, zone) ? r with { Away = true } : r).ToList();
        }
        return s;
    }

    private Task Delay(int ms) => opt.Pacing && ms > 0 ? Task.Delay(TimeSpan.FromMilliseconds(ms), time, Stopping) : Task.CompletedTask;

    private void Fire(Func<Task> work, string what)
    {
        _ = Task.Run(async () =>
        {
            try { await work(); }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (Exception e) { log.LogError(e, "{What} 失敗", what); }
        });
    }

    // ---------------- 公開的操作 ----------------

    /// <summary>有人在公開面板上說話（真人、旁白、代替角色）：重新開始自動續聊。</summary>
    public void OnPublicInput(int stageId)
    {
        var st = State(stageId);
        lock (st.Sync) { st.AiTurns = 0; st.Paused = false; st.Hands = []; }
        Fire(() => RunFloorAsync(stageId), "輪流發言");
    }

    /// <summary>角色的回覆時段開始了：最後一則是真人的話就接著回（暫停中不動）。</summary>
    public void Wake(int stageId) => Fire(() => RunFloorAsync(stageId), "輪流發言");

    public void Pause(int stageId)
    {
        var st = State(stageId);
        lock (st.Sync) st.Paused = true;
        store.Pulse(stageId);
    }

    /// <summary>「繼續」：再自動續聊一輪上限。</summary>
    public void Resume(int stageId)
    {
        var st = State(stageId);
        lock (st.Sync) { st.Paused = false; st.AiTurns = 0; }
        Fire(() => RunFloorAsync(stageId), "輪流發言");
    }

    /// <summary>點名某個角色發言。傳回 null 表示已開始；否則是不能點名的原因。</summary>
    public string? Nudge(int stageId, int roleId)
    {
        var st = State(stageId);
        lock (st.Sync)
        {
            if (st.Busy) return "等這一輪結束後再點名";
            st.Busy = true;
            st.Quiet[roleId] = 0;
        }
        Fire(() => NudgeAsync(stageId, roleId), "點名");
        return null;
    }

    public void CheckGoalLater(int stageId, bool manual) => Fire(() => CheckGoalAsync(stageId, manual), "目標判定");

    /// <summary>有真人正在輸入：角色先不開口（4.5 秒內有效，要持續送）。</summary>
    public void Typing(int stageId) => State(stageId).TypingAt = Now;

    private bool IsTyping(int stageId) => (Now - State(stageId).TypingAt).TotalMilliseconds < 4500;

    // ---------------- 寫入 ----------------

    private async Task AddSysAsync(int stageId, string text, Guid? round = null)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        await store.AddMessageAsync(db, new StageMessage { StageId = stageId, Kind = MessageKind.System, Text = text, HostOnly = true, SpeakerName = "系統", RoundId = round }, Stopping);
    }

    private async Task SpeakAsync(StageSnapshot s, RoleReply res, Guid round)
    {
        var role = s.Role(res.RoleId);
        if (role == null) return;
        // 「只影響下一次發言」的耳語用過了
        if (role.Whispers.Length > 0)
        {
            using var scope0 = scopes.CreateScope();
            await scope0.ServiceProvider.GetRequiredService<RoleStageDb>().StageRoles.Where(x => x.StageId == s.Id && x.RoleId == role.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.Whispers, ""), Stopping);
        }
        // 節奏：場次的速度與角色「每次最多幾則」（不改提示，只改怎麼送出）
        StagePacing pacing;
        StageChannel channel;
        int maxSetting;
        using (var scope1 = scopes.CreateScope())
        {
            var db1 = scope1.ServiceProvider.GetRequiredService<RoleStageDb>();
            var st1 = await db1.Stages.Where(x => x.Id == s.Id).Select(x => new { x.Pacing, x.Channel }).FirstOrDefaultAsync(Stopping);
            if (st1 == null) return;
            (pacing, channel) = (st1.Pacing, st1.Channel);
            maxSetting = await db1.Roles.Where(x => x.Id == role.Id).Select(x => x.MaxMessages).FirstOrDefaultAsync(Stopping);
        }
        var messages = Pacing.Shape(res.Messages, Pacing.Max(maxSetting));
        for (var i = 0; i < messages.Count; i++)
        {
            if (pacing == StagePacing.Human)
            {
                // 真人速度：依字數打字；第一則扣掉模型思考已經花掉的時間
                var wait = Pacing.Typing(messages[i], Random.Shared);
                if (i == 0) wait -= Now - s.Now;
                await TypeAsync(s.Id, channel, role.Id, wait);
            }
            else if (pacing == StagePacing.Fast && i > 0)
            {
                await Delay(450 + Math.Min(1400, messages[i].Length * 12));
            }
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
            if (!await db.Stages.AnyAsync(x => x.Id == s.Id && x.Status == StageStatus.Open, Stopping)) return;
            // 等回覆的時候被移出場次或從角色庫刪除了：不再發言
            if (!await db.StageRoles.AnyAsync(x => x.StageId == s.Id && x.RoleId == role.Id, Stopping)) return;
            await store.AddMessageAsync(db, new StageMessage
            {
                StageId = s.Id, Kind = MessageKind.Role, RoleId = role.Id, SpeakerName = role.Name, Text = messages[i], RoundId = round,
            }, Stopping);
        }
    }

    /// <summary>呼叫場次所接的外部平台（找不到就略過）。</summary>
    private async Task ChannelAsync(StageChannel channel, Func<RoleStage.Server.Channels.IStageChannel, Task> work)
    {
        using var scope = scopes.CreateScope();
        var ch = scope.ServiceProvider.GetServices<RoleStage.Server.Channels.IStageChannel>().FirstOrDefault(c => c.Kind == channel);
        if (ch != null) await work(ch);
    }

    /// <summary>真人速度的等待：每三秒讓外部平台顯示一次「正在輸入…」（ChatNow 的顯示會自己消失）。</summary>
    private async Task TypeAsync(int stageId, StageChannel channel, int roleId, TimeSpan wait)
    {
        if (!opt.Pacing || wait <= TimeSpan.Zero) return;
        var end = Now + wait;
        while (Now < end && !Stopping.IsCancellationRequested)
        {
            if (channel != StageChannel.None)
            {
                using var scope = scopes.CreateScope();
                var ch = scope.ServiceProvider.GetServices<RoleStage.Server.Channels.IStageChannel>().FirstOrDefault(c => c.Kind == channel);
                if (ch != null) await ch.TypingAsync(stageId, roleId, Stopping);
            }
            var left = end - Now;
            if (left <= TimeSpan.Zero) break;
            await Task.Delay(left < TimeSpan.FromSeconds(3) ? left : TimeSpan.FromSeconds(3), time, Stopping);
        }
    }

    /// <summary>成品的 keepThoughts 與 keepSelf：記下內心獨白與自評（和上次差不多的不記）。</summary>
    private async Task KeepThoughtsAsync(StageSnapshot s, IEnumerable<RoleReply> res, Guid round)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var lastMsg = s.Messages.LastOrDefault()?.Id;
        // 等回覆的時候被移出場次或從角色庫刪除的角色：不記內心獨白與自評
        var present = (await db.StageRoles.Where(x => x.StageId == s.Id).Select(x => x.RoleId).ToListAsync(Stopping)).ToHashSet();
        foreach (var x in res.Where(r => present.Contains(r.RoleId)))
        {
            if (x.SelfCheck != null)
            {
                var l = s.SelfChecks.LastOrDefault(c => c.RoleId == x.RoleId);
                // 判斷沒變就保留舊的那筆與數字（只有數字變是漂移）
                if (l == null || !TextUtil.Similar(l.View, x.SelfCheck.View))
                {
                    db.SelfChecks.Add(new SelfCheck { StageId = s.Id, RoleId = x.RoleId, Progress = x.SelfCheck.P, View = x.SelfCheck.View, Need = x.SelfCheck.Need, CreatedAt = Now });
                    var old = await db.SelfChecks.Where(c => c.StageId == s.Id && c.RoleId == x.RoleId).OrderByDescending(c => c.Id).Skip(19).ToListAsync(Stopping);
                    db.SelfChecks.RemoveRange(old);
                }
            }
            if (!s.ThoughtsOn || x.Thought.Length == 0 || s.Role(x.RoleId) == null) continue;
            var recent = s.Thoughts.Where(t => t.RoleId == x.RoleId).TakeLast(3);
            if (recent.Any(t => TextUtil.Similar(t.Text, x.Thought))) continue;
            db.Thoughts.Add(new Thought { StageId = s.Id, RoleId = x.RoleId, Text = x.Thought, AfterMessageId = lastMsg, RoundId = round, CreatedAt = Now });
        }
        await db.SaveChangesAsync(Stopping);
        var count = await db.Thoughts.CountAsync(t => t.StageId == s.Id, Stopping);
        if (count > 300)
        {
            var cut = await db.Thoughts.Where(t => t.StageId == s.Id).OrderBy(t => t.Id).Take(count - 300).ToListAsync(Stopping);
            db.Thoughts.RemoveRange(cut);
            await db.SaveChangesAsync(Stopping);
        }
    }

    // ---------------- 問角色 ----------------

    /// <summary>成品的 askRole：組提示、呼叫 AI、解析，並把完整提示與回覆記進送出紀錄。</summary>
    public async Task<RoleReply> AskRoleAsync(StageSnapshot s, SRole role, bool nudge, Guid round)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        // 隨附的圖片：他看得到的資料附圖，加上公開面板最近的附圖（成品的 collectAtt）
        var att = PromptBuilder.CollectAtt(s, role.Id, AiService.ImageLimit(await ai.ResolveAsync(s.AiProviderId, Stopping)));
        var prompt = PromptBuilder.Build(s, role, nudge, att);
        var images = await ImageStore.LoadAsync(db, att.Ids, Stopping);
        var sent = att.Ids.ToList();
        var leaks = LeakCheck.Find(prompt, role.Id, s, sent);
        var started = Now;
        RoleReply reply;
        AiResult? r = null;
        try
        {
            var effort = s.ThinkLite ? "low" : null;
            try { r = await ai.CompleteAsync(s.AiProviderId, new AiRequest(prompt, role.Tier, effort, images.Count > 0 ? images : null), Stopping); }
            catch (AiException e) when (images.Count > 0 && ImageStore.Rejected(e))
            {
                // 來源不接受圖片：不帶圖再送一次（提示不變，標示的圖片角色看不到）
                sent = [];
                r = await ai.CompleteAsync(s.AiProviderId, new AiRequest(prompt, role.Tier, effort), Stopping);
            }
            reply = RoleReply.Parse(role.Id, r.Text, nudge, role.Brief.Trim().Length > 0, s.Spectate);
        }
        catch (AiException e)
        {
            reply = new RoleReply { RoleId = role.Id, Error = e };
        }
        db.PromptLogs.Add(new PromptLog
        {
            StageId = s.Id, RoleId = role.Id, Purpose = PromptPurpose.Role, RoundId = round, Prompt = prompt, Response = r?.Text,
            Leaks = string.Join("\n", leaks), Error = reply.Error?.Message, ProviderId = r?.ProviderId, Model = r?.Model,
            InputTokens = r?.InputTokens, OutputTokens = r?.OutputTokens, DurationMs = r?.DurationMs ?? (int)(Now - started).TotalMilliseconds,
            Summary = reply.Summary(), CreatedAt = started, ImageIds = sent.Count > 0 ? ImageIdList.Join(sent) : null,
        });
        await db.SaveChangesAsync(Stopping);
        return reply;
    }

    private async Task<RoleReply[]> AskAllAsync(StageSnapshot s, List<int> ids, Guid round)
    {
        var res = new RoleReply[ids.Count];
        var next = -1;
        var workers = Enumerable.Range(0, Math.Min(Math.Max(1, opt.Parallel), ids.Count)).Select(async _ =>
        {
            int k;
            while ((k = Interlocked.Increment(ref next)) < ids.Count)
                res[k] = await AskRoleAsync(s, s.Role(ids[k])!, false, round);
        });
        await Task.WhenAll(workers);
        return res;
    }

    // ---------------- 輪流發言 ----------------

    private static bool Named(SRole r, string text) => new[] { r.Name }.Concat(r.Aliases).Any(n => n.Length > 0 && text.Contains(n, StringComparison.Ordinal));

    /// <summary>成品的 extCount：真人、旁白、代替角色的公開發言數（不含 AI 自己的發言）。</summary>
    private static int ExtCount(StageSnapshot s)
        => s.Messages.Count(m => !m.HostOnly && (m.IsHuman || m.IsNarr || (m.Kind == MessageKind.Role && m.Puppet)));

    private static int PubCount(StageSnapshot s) => s.Messages.Count(m => !m.HostOnly);

    /// <summary>成品的 waitQuiet：真人剛說完話時，等他安靜一段時間再開始（真人可能還在打下一則）。</summary>
    private async Task WaitQuietAsync(int stageId)
    {
        var st = State(stageId);
        var start = Now;
        try
        {
            while (true)
            {
                var s = await SnapAsync(stageId);
                if (s == null || st.Paused || s.Status != StageStatus.Open) return;
                var pub = s.Messages.Where(m => !m.HostOnly && !m.IsSys).ToList();
                var gaps = new List<double>();
                for (var i = 1; i < pub.Count; i++)
                {
                    var (a, b) = (pub[i - 1], pub[i]);
                    if (a.IsHuman && a.Who == b.Who)
                    {
                        var g = (b.At - a.At).TotalMilliseconds;
                        if (g > 0 && g < 45000) gaps.Add(g);
                    }
                }
                var gs = gaps.TakeLast(12).OrderBy(x => x).ToList();
                var lineGap = gs.Count < 3 ? 0 : gs[gs.Count / 2];
                var q = Math.Max(s.QuietSeconds * 1000.0, Math.Min(25000, lineGap * 1.3));
                var last = pub.LastOrDefault();
                var since = last is { IsHuman: true } ? (Now - last.At).TotalMilliseconds : double.PositiveInfinity;
                if ((since >= q && !IsTyping(stageId)) || (Now - start).TotalSeconds > 120) return;
                st.WaitingHuman = true;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(400, Math.Max(50, q - since))), time, Stopping);
            }
        }
        finally
        {
            st.WaitingHuman = false;
        }
    }

    public async Task RunFloorAsync(int stageId)
    {
        var st = State(stageId);
        lock (st.Sync)
        {
            if (st.Paused) return;
            if (st.Busy) { st.Again = true; return; }
            st.Busy = true;
            st.Again = false;
        }
        StageSnapshot? s = null;
        try
        {
            while (true)
            {
                s = await SnapAsync(stageId);
                if (s == null || st.Paused || s.Status != StageStatus.Open || st.AiTurns >= s.MaxTurns) break;
                var c = s.Roles.Where(r => !r.Muted && !r.Away).Select(r => r.Id).ToList();
                var last = s.Messages.LastOrDefault(m => !m.IsSys);
                if (c.Count > 1 && last is { Kind: MessageKind.Role }) c = c.Where(id => id != last.RoleId).ToList();
                // 角色都在回覆時段外：安靜等時段開始（開始時會接著回）
                if (c.Count == 0 && s.Roles.Any(r => r.Away && !r.Muted)) break;
                if (c.Count == 0) { await AddSysAsync(stageId, "目前沒有可以發言的角色。"); break; }
                {
                    // 連續三輪選擇沉默的角色隔輪才問，除非最後一句提到他，或請大家回應而他還沒回應
                    var lt = last?.Text ?? "";
                    var lh = PromptBuilder.LastHumanMsg(s);
                    var keep = c.Where(id =>
                    {
                        if (st.Quiet.GetValueOrDefault(id) >= 3 && !st.Skip.GetValueOrDefault(id) && !Named(s.Role(id)!, lt)
                            && !(PromptBuilder.ToAllMsg(lh) && !PromptBuilder.SpokeSince(s, lh!, id)))
                        {
                            st.Skip[id] = true;
                            return false;
                        }
                        st.Skip[id] = false;
                        return true;
                    }).ToList();
                    if (keep.Count > 0) c = keep;
                    // 請大家回應還沒回完時，只問還沒回應的
                    if (PromptBuilder.ToAllMsg(lh))
                    {
                        var open = c.Where(id => !PromptBuilder.SpokeSince(s, lh!, id)).ToList();
                        if (open.Count > 0) c = open;
                    }
                }
                await WaitQuietAsync(stageId);
                s = await SnapAsync(stageId);
                if (s == null || st.Paused || s.Status != StageStatus.Open) break;
                c = c.Where(id => s.Role(id) is { Muted: false, Away: false }).ToList();
                if (c.Count == 0) continue;
                var ver = PubCount(s) + "/" + s.UpdatedAt.Ticks;
                st.ExtSeen = ExtCount(s);
                var round = Guid.NewGuid();
                lock (st.Sync) foreach (var id in c) st.Thinking.Add(id);
                store.Pulse(stageId);
                // 接到聊天群組的場次：被問到的角色讀了這些訊息（平台顯示「已讀」）；回覆時段外、靜音的角色不讀
                if (s.Channel != StageChannel.None) foreach (var id in c) Fire(() => ChannelAsync(s.Channel, ch => ch.ReadAsync(stageId, id, Stopping)), "已讀");
                RoleReply[] res;
                try
                {
                    res = await AskAllAsync(s, c, round);
                }
                finally
                {
                    lock (st.Sync) st.Thinking.Clear();
                    store.Pulse(stageId);
                }
                var s2 = await SnapAsync(stageId);
                if (s2 == null || s2.Status != StageStatus.Open) break;
                // 思考時有人說話了：拿新的訊息重新問
                if (PubCount(s2) + "/" + s2.UpdatedAt.Ticks != ver) continue;
                await KeepThoughtsAsync(s, res, round);
                foreach (var x in res) st.Quiet[x.RoleId] = x.Error == null && x.Urgency == 0 ? st.Quiet.GetValueOrDefault(x.RoleId) + 1 : 0;
                // 旁觀的場次沒有人收尾：在場的角色最近一次都說可以告一段落時，自動續聊停下（同一處只停一次，「繼續」還能再聊一輪）
                if (s.Spectate)
                {
                    foreach (var x in res) if (x.Error == null && !x.Bad) st.Wrap[x.RoleId] = x.WrapUp;
                    var present = s.Roles.Where(r => !r.Muted && !r.Away).Select(r => r.Id).ToList();
                    if (present.Count > 0 && present.All(id => st.Wrap.GetValueOrDefault(id)) && st.WrapStop != PubCount(s))
                    {
                        st.WrapStop = PubCount(s);
                        await AddSysAsync(stageId, "在場的角色都覺得這段對話可以先告一段落，自動續聊先停在這裡。可以用旁白帶新的話題，或按「繼續」讓他們再聊。", round);
                        break;
                    }
                }
                var errs = res.Where(x => x.Error != null).ToList();
                if (errs.Count == res.Length)
                {
                    st.Paused = true;
                    st.LastError = errs[0].Error!.Message;
                    await AddSysAsync(stageId, "無法呼叫 AI：" + errs[0].Error!.Message + "，已暫停。", round);
                    break;
                }
                int? NameToId(string n) => s.Roles.FirstOrDefault(x => n.Length > 0 && (n == x.Name || n.Contains(x.Name, StringComparison.Ordinal)))?.Id;
                int Turns(int id) => s.Messages.Count(m => m.Kind == MessageKind.Role && m.RoleId == id);
                var yielded = new HashSet<int>();
                var favored = new HashSet<int>();
                foreach (var x in res)
                {
                    var t = NameToId(x.YieldTo);
                    if (t != null && t != x.RoleId) { yielded.Add(x.RoleId); favored.Add(t.Value); }
                }
                var want = res.Where(x => x.Messages.Count > 0 && x.Urgency > 0).ToList();
                var rnd = Random.Shared;
                var sp = want.Where(x => !yielded.Contains(x.RoleId))
                    .OrderByDescending(x => favored.Contains(x.RoleId) ? 1 : 0).ThenByDescending(x => x.Urgency).ThenBy(x => Turns(x.RoleId)).ThenBy(_ => rnd.Next())
                    .ToList();
                var ok = res.Where(x => x.Error == null && !x.Bad).ToList();
                var lastPub = s.Messages.LastOrDefault(m => !m.HostOnly && !m.IsSys);
                var humanLast = lastPub is { IsHuman: true };
                // 角色把一個完整的問題丟給真人：其他人不接話，等他回答
                var waitHost = !s.Spectate && !humanLast && ok.Count > 0 && ok.Count(x => x.Finished && PromptBuilder.IsHumanRef(s, x.AddressedTo)) * 2 > ok.Count;
                if (!s.Spectate && humanLast && st.UfFor != lastPub!.Id && ok.Count > 0 && ok.Count(x => !x.Finished) * 2 > ok.Count)
                {
                    st.UfFor = lastPub.Id;
                    await AddSysAsync(stageId, "多數角色判斷" + s.HumanName(lastPub) + "還沒說完，先等他。", round);
                    var t0 = Now;
                    var n0 = PubCount(s);
                    var wait = Math.Max(8000, s.QuietSeconds * 2000);
                    while ((Now - t0).TotalMilliseconds < wait && !st.Paused)
                    {
                        await Task.WhenAny(store.Changed(stageId), Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, wait)), time, Stopping));
                        var s3 = await SnapAsync(stageId);
                        if (s3 == null || s3.Status != StageStatus.Open || PubCount(s3) != n0) break;
                    }
                    continue;
                }
                // 旁觀的場次沒有人會來回答，不讓發言權空著：大家都讓了，最想說的人還是說；沒人想說，就請最久沒說話的人接話
                if (sp.Count == 0 && s.Spectate && want.Count > 0)
                    sp = want.OrderByDescending(x => x.Urgency).ThenBy(x => Turns(x.RoleId)).ThenBy(_ => rnd.Next()).ToList();
                if (sp.Count == 0 && s.Spectate)
                {
                    DateTime LastAt(int id) => s.Messages.LastOrDefault(m => m.Kind == MessageKind.Role && m.RoleId == id)?.At ?? DateTime.MinValue;
                    var pick = c.Where(id => !res.Any(x => x.RoleId == id && x.Error != null)).OrderBy(LastAt).Cast<int?>().FirstOrDefault();
                    if (pick == null) { await AddSysAsync(stageId, "這一輪沒有角色可以接話，自動續聊先停在這裡。", round); break; }
                    lock (st.Sync) st.Thinking.Add(pick.Value);
                    store.Pulse(stageId);
                    var round2 = Guid.NewGuid();
                    RoleReply x2;
                    try { x2 = await AskRoleAsync(s, s.Role(pick)!, true, round2); }
                    finally { lock (st.Sync) st.Thinking.Clear(); store.Pulse(stageId); }
                    var s5 = await SnapAsync(stageId);
                    if (s5 == null || s5.Status != StageStatus.Open) break;
                    await KeepThoughtsAsync(s, [x2], round2);
                    if (x2.Error == null && !x2.Bad) st.Wrap[pick.Value] = x2.WrapUp;
                    if (x2.Error != null || x2.Messages.Count == 0) { await AddSysAsync(stageId, "大家都沒有話要說，自動續聊先停在這裡。可以用旁白推進，或按「繼續」。", round2); break; }
                    if (st.Paused) break;
                    await SpeakAsync(s, x2, round2);
                    st.AiTurns++;
                    await Delay(300);
                    continue;
                }
                var humanWord = s.HumanLabels().Count == 1 ? s.HumanLabels()[0] : "真人";
                if (waitHost)
                {
                    await AddSysAsync(stageId, "剛才的問題是問" + string.Join("或", s.HumanLabels()) + "的，大家等他回答。", round);
                    break;
                }
                if (sp.Count == 0)
                {
                    st.Hands = [];
                    await AddSysAsync(stageId, want.Count > 0 ? "想發言的人都把話讓給了別人，等" + humanWord + "發言。" : "這一輪大家都選擇沉默，等" + humanWord + "發言。", round);
                    break;
                }
                st.Hands = want.Where(x => x.RoleId != sp[0].RoleId).Select(x => x.RoleId).ToList();
                await SpeakAsync(s, sp[0], round);
                st.AiTurns++;
                // 代答：分身是使用者本人，回完就等對方，不會自己接著再講
                if (s.Channel == StageChannel.Relay) break;
                // 說話的人在等真人回應：停在這裡，不再問所有人
                if (!s.Spectate && PromptBuilder.IsHumanRef(s, sp[0].ExpectReply))
                {
                    var s4 = await SnapAsync(stageId);
                    var lh = s4 == null ? null : PromptBuilder.LastHumanMsg(s4);
                    var pending = s4 != null && PromptBuilder.ToAllMsg(lh) && s4.Roles.Any(r => !r.Muted && !r.Away && !PromptBuilder.SpokeSince(s4, lh!, r.Id));
                    if (!pending) break;
                }
                if (errs.Any(x => x.ErrorCode == "rate_limited"))
                {
                    st.Paused = true;
                    await AddSysAsync(stageId, "觸發使用量限制，自動續聊已暫停，稍後按「繼續」。");
                    break;
                }
                await Delay(300);
            }
            s = await SnapAsync(stageId);
            if (s != null && s.Status == StageStatus.Open && !st.Paused && st.AiTurns >= s.MaxTurns)
                await AddSysAsync(stageId, "已達自動續聊上限 " + s.MaxTurns + " 輪，按「繼續」讓大家再聊。");
        }
        finally
        {
            bool again;
            lock (st.Sync)
            {
                st.Busy = false;
                st.Thinking.Clear();
                again = st.Again;
                st.Again = false;
            }
            store.Pulse(stageId);
            Fire(() => MaybeRecapAsync(stageId), "前情提要");
            var cur = await SnapAsync(stageId);
            if (again && cur != null)
            {
                if (ExtCount(cur) != st.ExtSeen) Fire(() => RunFloorAsync(stageId), "輪流發言");
            }
            else if (cur is { Status: StageStatus.Open, GoalAuto: true } && cur.Goal.Trim().Length > 0)
            {
                Fire(() => CheckGoalAsync(stageId, false), "目標判定");
            }
        }
    }

    private async Task NudgeAsync(int stageId, int roleId)
    {
        var st = State(stageId);
        RoleReply? res = null;
        try
        {
            var s = await SnapAsync(stageId);
            var role = s?.Role(roleId);
            if (s == null || role == null || s.Status != StageStatus.Open) return;
            await AddSysAsync(stageId, s.Spectate ? "請 " + role.Name + " 發言" : "主持人點名 " + role.Name + " 發言");
            lock (st.Sync) st.Thinking.Add(roleId);
            store.Pulse(stageId);
            s = await SnapAsync(stageId);
            var round = Guid.NewGuid();
            res = await AskRoleAsync(s!, role, true, round);
            lock (st.Sync) st.Thinking.Clear();
            await KeepThoughtsAsync(s!, [res], round);
            if (res.Error != null) await AddSysAsync(stageId, "點名 " + role.Name + " 失敗：" + res.Error.Message, round);
            else if (res.Messages.Count == 0) await AddSysAsync(stageId, role.Name + " 被點名，但選擇不發言。", round);
            else await SpeakAsync(s!, res, round);
        }
        finally
        {
            lock (st.Sync) { st.Busy = false; st.Thinking.Clear(); }
            store.Pulse(stageId);
        }
        var cur = await SnapAsync(stageId);
        if (res != null && res.Error == null && cur != null && (cur.Spectate || !PromptBuilder.IsHumanRef(cur, res.ExpectReply)))
        {
            lock (st.Sync) { st.AiTurns = 0; st.Paused = false; }
            await RunFloorAsync(stageId);
        }
    }

    // ---------------- 目標判定 ----------------

    public static GoalStateDto? ReadGoal(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<GoalStateDto>(json); }
        catch (JsonException) { return null; }
    }

    public async Task CheckGoalAsync(int stageId, bool manual)
    {
        var st = State(stageId);
        var s = await SnapAsync(stageId);
        if (s == null || s.Goal.Trim().Length == 0) return;
        var prev = ReadGoal(s.GoalState);
        if (!manual && prev != null && (prev.Done || prev.At == s.Messages.Count)) return;
        lock (st.Sync)
        {
            if (st.Judging) return;
            st.Judging = true;
        }
        store.Pulse(stageId);
        try
        {
            var prompt = PromptBuilder.JudgePrompt(s, prev?.Handled ?? []);
            AiResult? r = null;
            string? err = null;
            JsonObject? j = null;
            try
            {
                r = await ai.CompleteAsync(s.AiProviderId, new AiRequest(prompt), Stopping);
                j = TextUtil.ParseJson(r.Text);
                if (j == null) err = "回覆不是有效的 JSON";
            }
            catch (AiException e)
            {
                err = e.Message;
            }
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
            db.PromptLogs.Add(new PromptLog
            {
                StageId = stageId, Purpose = PromptPurpose.Judge, Prompt = prompt, Response = r?.Text, Error = err, ProviderId = r?.ProviderId, Model = r?.Model,
                InputTokens = r?.InputTokens, OutputTokens = r?.OutputTokens, DurationMs = r?.DurationMs ?? 0, CreatedAt = Now,
                Summary = j == null ? "失敗" : "進度 " + TextUtil.JsRound(TextUtil.Num(j["progress"])) + "%",
            });
            await db.SaveChangesAsync(Stopping);
            if (j == null)
            {
                if (manual) await AddSysAsync(stageId, "目標檢查失敗：" + err);
                return;
            }
            static List<string> List(JsonNode? v) => (v is JsonArray a ? a.Select(TextUtil.Flat) : v != null ? [TextUtil.Flat(v)] : Enumerable.Empty<string>())
                .Where(x => x.Length > 0).Take(8).ToList();
            var before = (prev?.Handled ?? []).ToHashSet();
            var state = new GoalStateDto(j["done"] is JsonValue dv && dv.TryGetValue<bool>(out var dd) && dd,
                Math.Max(0, Math.Min(100, TextUtil.JsRound(TextUtil.Num(j["progress"])))), List(j["handled"]), List(j["missing"]),
                TextUtil.Clip(TextUtil.Flat(j["reason"]), 300), s.Messages.Count, Now);
            var newly = j["newly"] is JsonArray ? List(j["newly"]) : state.Handled.Where(x => !before.Contains(x)).ToList();
            var stage = await db.Stages.FirstAsync(x => x.Id == stageId, Stopping);
            stage.GoalState = JsonSerializer.Serialize(state);
            await db.SaveChangesAsync(Stopping);
            // 達成只通知主持人；要不要繼續聊由真人決定
            if (state.Done && prev is not { Done: true }) await AddSysAsync(stageId, "目標判定：全部達成。" + state.Reason);
            else if (newly.Count > 0) await AddSysAsync(stageId, "目標判定：新達成「" + string.Join("」「", newly) + "」（進度 " + state.Progress + "%）");
            else if (manual) await AddSysAsync(stageId, "目標進度 " + state.Progress + "%" + (state.Reason.Length > 0 ? "：" + state.Reason : ""));
        }
        finally
        {
            lock (st.Sync) st.Judging = false;
            store.Pulse(stageId);
        }
    }

    // ---------------- 前情提要 ----------------

    public async Task MaybeRecapAsync(int stageId)
    {
        var st = State(stageId);
        var s = await SnapAsync(stageId);
        if (s == null) return;
        var pub = PromptBuilder.Public(s).ToList();
        var target = pub.Count - PromptBuilder.RecapWindow;
        if (target - s.RecapUpto < PromptBuilder.RecapStep) return;
        lock (st.Sync)
        {
            if (st.Recapping) return;
            st.Recapping = true;
        }
        try
        {
            var prompt = PromptBuilder.RecapPrompt(s, pub.Skip(s.RecapUpto).Take(target - s.RecapUpto));
            AiResult? r = null;
            string? err = null;
            try { r = await ai.CompleteAsync(s.AiProviderId, new AiRequest(prompt, "quick"), Stopping); }
            catch (AiException e) { err = e.Message; }
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
            db.PromptLogs.Add(new PromptLog
            {
                StageId = stageId, Purpose = PromptPurpose.Recap, Prompt = prompt, Response = r?.Text, Error = err, ProviderId = r?.ProviderId, Model = r?.Model,
                InputTokens = r?.InputTokens, OutputTokens = r?.OutputTokens, DurationMs = r?.DurationMs ?? 0, CreatedAt = Now, Summary = err == null ? "前情提要" : "失敗",
            });
            var text = r?.Text.Trim() ?? "";
            if (text.Length > 0)
            {
                var stage = await db.Stages.FirstAsync(x => x.Id == stageId, Stopping);
                stage.RecapText = TextUtil.Clip(text, 1500);
                stage.RecapUpto = target;
            }
            await db.SaveChangesAsync(Stopping);
        }
        finally
        {
            lock (st.Sync) st.Recapping = false;
        }
    }

    // ---------------- 限時 ----------------

    /// <summary>上傳後一天還沒用在任何場次的圖片刪掉。</summary>
    public async Task CleanupImagesAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var cut = Now.AddDays(-1);
        await db.StageImages.Where(i => i.StageId == null && i.CreatedAt < cut).ExecuteDeleteAsync(ct);
    }

    /// <summary>限時到的場次結束（由背景服務定期呼叫）。</summary>
    public async Task EndTimedOutAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var now = Now;
        var due = await db.Stages.Where(x => x.Status == StageStatus.Open && x.LimitMinutes > 0 && x.StartedAt != null).ToListAsync(ct);
        foreach (var s in due.Where(x => x.StartedAt!.Value.AddMinutes(x.LimitMinutes) <= now))
        {
            s.Status = StageStatus.Ended;
            s.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            Pause(s.Id);
            await store.AddMessageAsync(db, new StageMessage { StageId = s.Id, Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統", Text = "時間到：" + s.LimitMinutes + " 分鐘的討論時間結束" }, ct);
        }
    }
}

/// <summary>啟動時套用資料庫遷移；之後定期檢查限時。</summary>
public sealed class EngineHostedService(StageEngine engine, Infrastructure.DatabaseConfig db, IServiceProvider sp, ILogger<EngineHostedService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (db.IsConfigured && !db.IsReady)
        {
            try { await db.MigrateAsync(sp, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "無法連線或建立資料庫，請到 /setup 檢查設定");
            }
        }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (db.IsReady)
                {
                    await engine.EndTimedOutAsync(ct);
                    await engine.CleanupImagesAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { log.LogWarning(e, "檢查限時失敗"); }
        }
    }
}
