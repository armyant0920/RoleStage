using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Relay;

/// <summary>擴充功能看到的一個對話（列表上的一列）。</summary>
public sealed record RelayChatInput(string Key, string Name, bool IsGroup, string? Preview, string? Time, int Unread);

/// <summary>擴充功能定期送來的對話列表。Me 是頁面上自己的名字；Agent 是擴充功能的狀態說明。</summary>
public sealed record RelaySnapshotRequest(string? Platform, string? Me, string? Agent, List<RelayChatInput>? Chats);

/// <summary>
/// Read：要打開讀完整訊息的對話（依列表順序）；Paused：代答暫停中；HasPersona：選好分身了；
/// Modes：列表上每個對話的處理方式（面板顯示、讓使用者直接在 Team+ 裡設定）。
/// </summary>
public sealed record RelaySnapshotResult(List<string> Read, bool Paused, bool HasPersona, Dictionary<string, RelayMode> Modes, string AgentVersion,
    Dictionary<string, string> Activity, int Suggestions = 0);

public sealed record RelayModeRequest(string? Platform, string Key, RelayMode Mode);

/// <summary>畫面上的一則訊息。Date 是畫面上的日期分隔，Time 是訊息旁的時間；平台沒有訊息編號，用這些加上內容辨認同一則。</summary>
/// <summary>
/// 讀到的一則訊息。Image：相片（data:image/…;base64，擴充功能縮過），會附在訊息上給看得懂圖的模型；
/// Quote：這則回覆了哪一則（「回覆」的引用），加在內容前面。兩者都不影響辨認碼。
/// </summary>
public sealed record RelayMsgInput(string? Date, string? Time, string? Sender, string? Text, bool Mine, string? Image = null, string? Quote = null);

/// <summary>打開的對話裡看得到的訊息（由舊到新）。Preview/Time 是讀的當下列表上的內容，用來判斷之後有沒有新訊息。</summary>
public sealed record RelayMessagesRequest(string? Platform, string Key, string? Name, bool IsGroup, string? Preview, string? Time, List<RelayMsgInput>? Messages);

public sealed record RelayMessagesResult(int Added, int Matched, bool History);

/// <summary>要送出的回覆。SendAfter 之前可以在面板取消。</summary>
public sealed record RelayOutItem(long Id, string Key, string Name, string Text, DateTime SendAfter);

public sealed record RelayDraftItem(long Id, int ConversationId, string Key, string Name, string Text, DateTime CreatedAt, string? Note);

public sealed record RelayOutbox(bool Paused, List<RelayOutItem> Send, List<RelayDraftItem> Drafts)
{
    /// <summary>這把金鑰能不能核准送出（不能時，面板請使用者到 RoleStage 的管理頁核准）。</summary>
    public bool CanApprove { get; init; } = true;
}

/// <summary>
/// 代答（DESIGN 4.6）：瀏覽器擴充功能讀使用者自己帳號收到的訊息，RoleStage 依使用者的規則，以「分身」角色寫回覆，
/// 擴充功能再把回覆打進聊天軟體送出。每個對話對應一場，訊息、送出紀錄、記憶都沿用場次的機制。
/// </summary>
public sealed partial class RelayService(RoleStageDb db, StageService stages, StageStore store, TimeProvider time, StageEngine engine, EngineOptions opt)
{
    public const string DefaultPlatform = "teamplus";
    /// <summary>程式資料夾裡 extensions/teamplus 的版本（manifest.json）。擴充功能比這個舊時，面板與「代答」頁提醒重新載入。</summary>
    public const string AgentVersion = "0.14.0";

    /// <summary>擴充功能回報的版本（「擴充功能 0.2.0，…」），比目前的舊就傳回它。</summary>
    public static string? OutdatedAgent(string? agentInfo)
    {
        var m = AgentVersionText().Match(agentInfo ?? "");
        if (!m.Success) return null;
        return Version.TryParse(m.Groups[1].Value, out var v) && v < Version.Parse(AgentVersion) ? m.Groups[1].Value : null;
    }

    [GeneratedRegex(@"擴充功能\s*(\d+\.\d+\.\d+)")]
    private static partial Regex AgentVersionText();
    /// <summary>訊息的 ExternalId 前綴：平台上的訊息（以內容辨認）與我們送出、還沒在畫面上對到的。</summary>
    public const string MessagePrefix = "rl-", SentPrefix = "rl-sent-";
    /// <summary>第一次讀一個對話時，只留最近幾則當背景。</summary>
    public const int HistoryKeep = 20;
    /// <summary>自動回覆超過這麼久還沒送出（例如擴充功能關了），改成草稿。</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private static string Platform(string? p) => string.IsNullOrWhiteSpace(p) ? DefaultPlatform : TextUtil.Clip(p.Trim().ToLowerInvariant(), 16);

    public async Task<RelayProfile> ProfileAsync(int clientId, CancellationToken ct)
    {
        var p = await db.RelayProfiles.FirstOrDefaultAsync(x => x.ClientId == clientId, ct);
        if (p != null) return p;
        p = new RelayProfile { ClientId = clientId };
        db.RelayProfiles.Add(p);
        await db.SaveChangesAsync(ct);
        return p;
    }

    /// <summary>列表上這一列的內容，和上次讀完時一樣就不用再讀。</summary>
    public static string Mark(string? preview, string? time) => TextUtil.Clip((preview ?? "").Trim() + "|" + (time ?? "").Trim(), 400);

    // ---------------- 對話列表 ----------------

    public async Task<RelaySnapshotResult> SnapshotAsync(int clientId, RelaySnapshotRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform);
        var p = await ProfileAsync(clientId, ct);
        if (!string.IsNullOrWhiteSpace(req.Me)) p.MeName = TextUtil.Clip(req.Me.Trim(), 100);
        p.AgentInfo = string.IsNullOrWhiteSpace(req.Agent) ? p.AgentInfo : TextUtil.Clip(req.Agent.Trim(), 300);
        p.LastSeenAt = Now;
        var chats = (req.Chats ?? []).Where(c => !string.IsNullOrWhiteSpace(c.Key)).Take(300).ToList();
        var keys = chats.Select(c => c.Key.Trim()).ToList();
        var existing = await db.RelayConversations.Where(x => x.ClientId == clientId && x.Platform == platform && keys.Contains(x.Key)).ToDictionaryAsync(x => x.Key, ct);
        var read = new List<string>();
        var order = 0;
        foreach (var c in chats)
        {
            var key = TextUtil.Clip(c.Key.Trim(), 100);
            if (!existing.TryGetValue(key, out var conv))
            {
                conv = new RelayConversation { ClientId = clientId, Platform = platform, Key = key, CreatedAt = Now };
                db.RelayConversations.Add(conv);
                existing[key] = conv;
            }
            if (!string.IsNullOrWhiteSpace(c.Name)) conv.Name = TextUtil.Clip(c.Name.Trim(), 200);
            conv.IsGroup = c.IsGroup;
            conv.ListOrder = order++;
            // 忽略的對話：連預覽都不存
            var ignore = conv.Mode == RelayMode.Ignore;
            conv.Preview = ignore ? "" : TextUtil.Clip((c.Preview ?? "").Trim(), 300);
            conv.PreviewTime = ignore ? "" : TextUtil.Clip((c.Time ?? "").Trim(), 40);
            conv.Unread = ignore ? 0 : Math.Max(0, c.Unread);
            conv.UpdatedAt = Now;
            var mark = Mark(c.Preview, c.Time);
            if (RelayModes.Reads(conv.Mode) && !p.Paused && (conv.FirstReadAt == null || conv.ReadMark != mark)) read.Add(key);
        }
        await db.SaveChangesAsync(ct);
        var hasPersona = p.RoleId is int rid && await db.Roles.AnyAsync(r => r.Id == rid, ct);
        var activity = await ActivityAsync(existing.Values.Where(c => RelayModes.Reads(c.Mode)).ToList(), p, hasPersona, ct);
        var suggestions = await db.RelaySuggestions.CountAsync(x => x.ClientId == clientId && x.Status == RelaySuggestionStatus.New, ct);
        return new RelaySnapshotResult(read, p.Paused, hasPersona, existing.Values.ToDictionary(c => c.Key, c => c.Mode), AgentVersion, activity, suggestions);
    }

    /// <summary>
    /// 每個會讀的對話現在的狀況（給面板與「代答」頁看）：還沒讀過、等新訊息、分身正在寫、有草稿、規則設定不回、分身這次沒回。
    /// </summary>
    public async Task<Dictionary<string, string>> ActivityAsync(List<RelayConversation> convs, RelayProfile p, bool hasPersona, CancellationToken ct)
    {
        var result = new Dictionary<string, string>();
        var ids = convs.Where(c => c.StageId != null).Select(c => c.StageId!.Value).ToList();
        var last = await db.StageMessages.AsNoTracking()
            .Where(m => ids.Contains(m.StageId) && !m.HostOnly && m.RetractedAt == null && (m.Kind == MessageKind.Human || m.Kind == MessageKind.Role))
            .GroupBy(m => m.StageId).Select(g => g.OrderByDescending(m => m.Seq).First()).ToListAsync(ct);
        var waiting = await db.StageMessages.AsNoTracking()
            .Where(m => ids.Contains(m.StageId) && m.Kind == MessageKind.Role && m.RetractedAt == null
                && (m.OutboundState == OutboundState.Draft || m.OutboundState == OutboundState.Pending || m.OutboundState == OutboundState.Approved))
            .GroupBy(m => m.StageId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var zone = ReplyHours.Zone(opt.TimeZone);
        foreach (var c in convs)
        {
            var m = c.StageId is int sid ? last.FirstOrDefault(x => x.StageId == sid) : null;
            string text;
            if (c.FirstReadAt == null || c.StageId == null) text = "還沒讀過：打開這個對話就會讀（之前的訊息只當背景）";
            else if (c.Mode == RelayMode.ReadOnly) text = "只讀不回：等新訊息" + (m != null ? "（最後一則 " + Who(m) + "）" : "");
            else if (waiting.TryGetValue(c.StageId.Value, out var n)) text = n + " 則回覆等你確認或送出";
            else if (engine.State(c.StageId.Value).Busy) text = "分身正在寫回覆…";
            else if (m == null) text = "等對方傳新訊息";
            else if (m.Kind == MessageKind.Role) text = "已回覆，等對方傳新訊息";
            else if (!hasPersona) text = "對方有新訊息，但還沒選分身，不會寫回覆";
            else if (Blocked(c, p, m.Text, Now, zone) is string why) text = "對方有新訊息，但" + why;
            else if (m.CreatedAt <= c.FirstReadAt) text = "等對方傳新訊息（讀到的都是之前的訊息，只當背景）";
            else text = "對方有新訊息，分身這次判斷不用回";
            result[c.Key] = text;
        }
        return result;
    }

    private static string Who(StageMessage m) => (m.Kind == MessageKind.Role ? "你" : m.SpeakerName) + "：" + TextUtil.Clip(m.Text.Replace("\n", " "), 20);

    /// <summary>在面板直接設定一個對話的處理方式（對話要先出現在列表上）。</summary>
    public async Task<RelayMode> SetModeAsync(int clientId, RelayModeRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform);
        var key = (req.Key ?? "").Trim();
        var conv = await db.RelayConversations.FirstOrDefaultAsync(x => x.ClientId == clientId && x.Platform == platform && x.Key == key, ct)
            ?? throw new StageException(404, "conversation_not_found", "RoleStage 還沒看到這個對話，請稍等幾秒再試");
        conv.Mode = Enum.IsDefined(req.Mode) ? req.Mode : RelayMode.Record;
        if (conv.Mode == RelayMode.Ignore) (conv.Preview, conv.PreviewTime, conv.Unread) = ("", "", 0);
        conv.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return conv.Mode;
    }

    // ---------------- 訊息 ----------------

    /// <summary>同一則訊息每次讀到的辨認碼（日期、時間、傳送者、內容，加上同樣內容的第幾則）。</summary>
    public static string Fingerprint(string key, RelayMsgInput m, int occurrence)
    {
        var raw = string.Join("\u001f", key, m.Date ?? "", m.Time ?? "", m.Mine ? "\u0001me" : m.Sender ?? "", Normalize(m.Text), occurrence);
        return MessagePrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32].ToLowerInvariant();
    }

    /// <summary>比對用：空白合併、去頭尾。</summary>
    public static string Normalize(string? text) => Spaces().Replace((text ?? "").Trim(), " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static string HumanId(string sender)
        => "rl-u-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sender)))[..16].ToLowerInvariant();

    public async Task<RelayMessagesResult> IngestAsync(int clientId, RelayMessagesRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform);
        var key = TextUtil.Clip((req.Key ?? "").Trim(), 100);
        if (key.Length == 0) throw new StageException(400, "key_required", "缺少對話代號");
        var p = await ProfileAsync(clientId, ct);
        var conv = await db.RelayConversations.FirstOrDefaultAsync(x => x.ClientId == clientId && x.Platform == platform && x.Key == key, ct);
        // 不讀的處理方式（不代答、忽略）不存訊息
        if (conv != null && !RelayModes.Reads(conv.Mode)) return new RelayMessagesResult(0, 0, false);
        if (conv == null)
        {
            conv = new RelayConversation { ClientId = clientId, Platform = platform, Key = key, CreatedAt = Now, UpdatedAt = Now };
            db.RelayConversations.Add(conv);
        }
        if (!string.IsNullOrWhiteSpace(req.Name)) conv.Name = TextUtil.Clip(req.Name.Trim(), 200);
        conv.IsGroup = req.IsGroup;
        await db.SaveChangesAsync(ct);
        var s = await EnsureStageAsync(conv, p, ct);

        // 由舊到新；同樣內容的第幾則用來分辨重複的訊息
        var all = (req.Messages ?? []).Where(m => !string.IsNullOrWhiteSpace(m.Text)).ToList();
        var counts = new Dictionary<string, int>();
        var items = all.Select(m =>
        {
            var basis = Fingerprint(key, m, 0);
            var n = counts[basis] = counts.GetValueOrDefault(basis) + 1;
            return (Msg: m, Fp: Fingerprint(key, m, n));
        }).ToList();
        var history = conv.FirstReadAt == null;
        if (history) items = items.Skip(Math.Max(0, items.Count - HistoryKeep)).ToList();
        var fps = items.Select(x => x.Fp).ToList();
        var known = (await db.StageMessages.Where(m => m.StageId == s.Id && m.ExternalId != null && fps.Contains(m.ExternalId)).Select(m => m.ExternalId!).ToListAsync(ct)).ToHashSet();
        var persona = s.Roles.Select(r => r.RoleId).FirstOrDefault();
        int added = 0, matched = 0;
        // 相片：存成這一場的附圖，給看得懂圖的模型看；格式不對或太大就只留文字
        async Task<List<long>?> ImageAsync(RelayMsgInput m)
        {
            if (string.IsNullOrEmpty(m.Image)) return null;
            try { return [(await stages.UploadImageAsync(s.Id, m.Image, ct)).Id]; }
            catch (StageException) { return null; }
        }
        foreach (var (m, fp) in items)
        {
            if (known.Contains(fp))
            {
                // 之前存過、但當時沒有抓到相片的（擴充功能舊版、或下載失敗）：補上
                if (!string.IsNullOrEmpty(m.Image)
                    && await db.StageMessages.FirstOrDefaultAsync(x => x.StageId == s.Id && x.ExternalId == fp && x.ImageIds == null, ct) is { } old
                    && await ImageAsync(m) is { } fill)
                {
                    old.ImageIds = ImageIdList.Join(fill);
                    await db.SaveChangesAsync(ct);
                }
                continue;
            }
            var quote = string.IsNullOrWhiteSpace(m.Quote) ? "" : "（回覆「" + TextUtil.Clip(Normalize(m.Quote), 80) + "」）";
            var text = TextUtil.Clip(quote + m.Text!.Trim(), 4000);
            if (m.Mine)
            {
                // 我們送出的回覆出現在畫面上：對到那一則，不重複記
                var norm = Normalize(text);
                var sent = (await db.StageMessages.Where(x => x.StageId == s.Id && x.Kind == MessageKind.Role && x.ExternalId != null && x.ExternalId.StartsWith(SentPrefix))
                    .OrderBy(x => x.Seq).ToListAsync(ct)).FirstOrDefault(x => Normalize(x.Text) == norm);
                if (sent != null)
                {
                    sent.ExternalId = fp;
                    await db.SaveChangesAsync(ct);
                    matched++;
                    continue;
                }
                // 自己在聊天軟體打的：當成分身說過的話（不會再送出）
                if (persona != 0)
                {
                    var role = s.Roles.First(r => r.RoleId == persona).Role;
                    var mine = await ImageAsync(m);
                    await store.AddMessageAsync(db, new StageMessage
                    {
                        StageId = s.Id, Kind = MessageKind.Role, RoleId = persona, SpeakerName = role.Name, Text = text, ExternalId = fp,
                        ImageIds = mine != null ? ImageIdList.Join(mine) : null,
                    }, ct);
                }
                else
                {
                    await stages.PostHumanAsync(s, new HumanInput("rl-me", "我" + (p.MeName.Length > 0 ? "（" + p.MeName + "）" : "")), text, fp, ct, await ImageAsync(m), trigger: false);
                }
                added++;
                continue;
            }
            var sender = string.IsNullOrWhiteSpace(m.Sender) ? (conv.IsGroup ? "群組成員" : conv.Name) : m.Sender.Trim();
            await stages.PostHumanAsync(s, new HumanInput(HumanId(sender), TextUtil.Clip(sender, 64)), text, fp, ct, await ImageAsync(m), trigger: !history);
            added++;
        }
        if (history) conv.FirstReadAt = Now;
        if (req.Preview != null || req.Time != null) conv.ReadMark = Mark(req.Preview, req.Time);
        conv.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return new RelayMessagesResult(added, matched, history);
    }

    /// <summary>對話的場次：還沒有就建立（接到 Relay、真人速度）；分身換了就換場上的角色。</summary>
    public async Task<Stage> EnsureStageAsync(RelayConversation conv, RelayProfile p, CancellationToken ct)
    {
        var persona = conv.RoleId ?? p.RoleId;
        if (persona != null && !await db.Roles.AnyAsync(r => r.Id == persona, ct)) persona = null;
        Stage? s = conv.StageId is int sid ? await db.Stages.Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).FirstOrDefaultAsync(x => x.Id == sid, ct) : null;
        if (s == null)
        {
            var pname = RoleStage.Server.Platforms.PlatformCatalog.NameOf(conv.Platform);
            var name = (conv.IsGroup ? pname + " 群組：" : pname + "：") + (conv.Name.Length > 0 ? conv.Name : conv.Key);
            s = await stages.CreateAsync(conv.ClientId, name, null, "relay-" + conv.Platform + "-" + conv.Key, persona is int r ? [r] : [], ct);
            s.Channel = StageChannel.Relay;
            s.Pacing = StagePacing.Human;
            // 對方常常一句一句打：等他停一下再回
            s.QuietSeconds = 8;
            await db.SaveChangesAsync(ct);
            conv.StageId = s.Id;
            await db.SaveChangesAsync(ct);
            s = await db.Stages.Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).FirstAsync(x => x.Id == s.Id, ct);
        }
        if (persona is int want && s.Roles.All(r => r.RoleId != want))
        {
            foreach (var other in s.Roles.Select(r => r.RoleId).ToList()) await stages.RemoveRoleAsync(s, other, ct);
            await stages.AddRoleAsync(s, want, announce: false, ct);
        }
        if (s.Status == StageStatus.Ended) await stages.SetStatusAsync(s, StageStatus.Open, ct);
        return s;
    }

    // ---------------- 規則 ----------------

    private static IEnumerable<string> Words(string list)
        => list.Split(new[] { '\n', ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// 這個對話現在能不能代答：不是只記錄、沒有暫停、在時段內，最後一則別人的話符合關鍵字，群組只在被 @ 時回（有設定的話）。
    /// 不能的話引擎不問分身（就像不在場）。
    /// </summary>
    public static bool Allows(RelayConversation conv, RelayProfile p, string? lastHumanText, DateTime utc, TimeZoneInfo zone)
        => Blocked(conv, p, lastHumanText, utc, zone) == null;

    /// <summary>依規則不回覆的原因；可以回覆時傳回 null。</summary>
    public static string? Blocked(RelayConversation conv, RelayProfile p, string? lastHumanText, DateTime utc, TimeZoneInfo zone)
    {
        if (!RelayModes.Replies(conv.Mode)) return "這個對話設定為不回覆";
        if (p.Paused) return "代答暫停中";
        if (conv.ReplyHours.Length > 0 && !ReplyHours.IsOpen(conv.ReplyHours, utc, zone)) return "現在不在回覆時段（" + conv.ReplyHours + "）";
        var t = lastHumanText ?? "";
        var include = Words(conv.Include).ToList();
        if (include.Count > 0 && !include.Any(w => t.Contains(w, StringComparison.OrdinalIgnoreCase))) return "最後一則沒有「含哪些字才回」的字";
        if (Words(conv.Exclude).FirstOrDefault(w => t.Contains(w, StringComparison.OrdinalIgnoreCase)) is string ex) return "最後一則含有不回的字「" + ex + "」";
        if (conv.IsGroup && conv.MentionOnly && (p.MeName.Length == 0 || !t.Contains("@" + p.MeName, StringComparison.Ordinal))) return "設定為只在有人 @你 時回";
        return null;
    }

    // ---------------- 待送與草稿 ----------------

    /// <summary>
    /// 擴充功能要送的回覆與等待決定的草稿。自動回覆在這裡把關：對話改成草稿模式、暫停中、超過每小時上限、太久沒送出的，改成草稿。
    /// 主持頁「代替角色發言」的直接放行（那是使用者自己寫的）。
    /// </summary>
    public async Task<RelayOutbox> OutboxAsync(int clientId, CancellationToken ct)
    {
        var p = await ProfileAsync(clientId, ct);
        var list = await (from m in db.StageMessages
                          join c in db.RelayConversations on m.StageId equals c.StageId
                          where c.ClientId == clientId && m.Kind == MessageKind.Role && m.RetractedAt == null
                              && (m.OutboundState == OutboundState.Pending || m.OutboundState == OutboundState.Draft || m.OutboundState == OutboundState.Approved)
                          orderby m.Id
                          select new { M = m, C = c }).ToListAsync(ct);
        var hourAgo = Now.AddHours(-1);
        var sentLastHour = await (from m in db.StageMessages
                                  join c in db.RelayConversations on m.StageId equals c.StageId
                                  where c.ClientId == clientId && m.Kind == MessageKind.Role && m.OutboundState == OutboundState.Sent && !m.Puppet && m.CreatedAt >= hourAgo
                                  select m.Id).CountAsync(ct);
        var send = new List<RelayOutItem>();
        var drafts = new List<RelayDraftItem>();
        foreach (var x in list)
        {
            var (m, c) = (x.M, x.C);
            if (m.OutboundState == OutboundState.Pending && !m.Puppet)
            {
                string? why = c.Mode != RelayMode.Auto ? "草稿模式" : p.Paused ? "代答暫停中" : Now - m.CreatedAt > StaleAfter ? "太久沒送出（擴充功能可能沒開）"
                    : sentLastHour >= p.HourlyCap ? "超過每小時 " + p.HourlyCap + " 則的上限" : null;
                if (why != null)
                {
                    m.OutboundState = OutboundState.Draft;
                    m.OutboundError = c.Mode != RelayMode.Auto ? null : "改成草稿：" + why;
                }
                else
                {
                    sentLastHour++;
                    send.Add(new RelayOutItem(m.Id, c.Key, c.Name, m.Text, m.CreatedAt.AddSeconds(Math.Clamp(p.AutoDelaySeconds, 0, 300))));
                    continue;
                }
            }
            if (m.OutboundState is OutboundState.Approved or OutboundState.Pending)
                send.Add(new RelayOutItem(m.Id, c.Key, c.Name, m.Text, Now));
            else
                drafts.Add(new RelayDraftItem(m.Id, c.Id, c.Key, c.Name, m.Text, m.CreatedAt, m.OutboundError));
        }
        await db.SaveChangesAsync(ct);
        return new RelayOutbox(p.Paused, send, drafts);
    }

    private async Task<StageMessage> OwnedAsync(int clientId, long id, CancellationToken ct)
        => await (from m in db.StageMessages
                  join c in db.RelayConversations on m.StageId equals c.StageId
                  where c.ClientId == clientId && m.Id == id && m.Kind == MessageKind.Role
                  select m).FirstOrDefaultAsync(ct)
           ?? throw new StageException(404, "message_not_found", "找不到這則回覆");

    /// <summary>擴充功能送出的結果。成功的先記成「已送出、等畫面上對到」；失敗的主持頁會看到原因。</summary>
    public async Task AckAsync(int clientId, long id, bool ok, string? error, CancellationToken ct)
    {
        var m = await OwnedAsync(clientId, id, ct);
        if (m.OutboundState is not (OutboundState.Pending or OutboundState.Approved)) return;
        if (ok)
        {
            m.OutboundState = OutboundState.Sent;
            m.OutboundError = null;
            m.ExternalId ??= SentPrefix + m.Id;
            await db.SaveChangesAsync(ct);
            return;
        }
        m.OutboundState = OutboundState.Failed;
        m.OutboundError = TextUtil.Clip(string.IsNullOrWhiteSpace(error) ? "送出失敗" : error.Trim(), 300);
        await db.SaveChangesAsync(ct);
        await store.AddMessageAsync(db, new StageMessage
        {
            StageId = m.StageId, Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統",
            Text = TextUtil.Clip("這則回覆沒有送出：" + m.OutboundError, 500),
        }, ct);
    }

    /// <summary>倒數中取消自動送出：改成草稿，之後還能決定送不送。</summary>
    public async Task HoldAsync(int clientId, long id, CancellationToken ct)
    {
        var m = await OwnedAsync(clientId, id, ct);
        if (m.OutboundState != OutboundState.Pending) return;
        m.OutboundState = OutboundState.Draft;
        m.OutboundError = "已取消自動送出";
        await db.SaveChangesAsync(ct);
    }

    /// <summary>核准草稿（可以改內容）。</summary>
    public async Task ApproveAsync(int clientId, long id, string? text, CancellationToken ct)
    {
        var m = await OwnedAsync(clientId, id, ct);
        if (m.OutboundState is not (OutboundState.Draft or OutboundState.Pending)) throw new StageException(409, "not_draft", "這則已經處理過了");
        if (!string.IsNullOrWhiteSpace(text)) m.Text = TextUtil.Clip(text.Trim(), 4000);
        m.OutboundState = OutboundState.Approved;
        m.OutboundError = null;
        await db.SaveChangesAsync(ct);
        store.Pulse(m.StageId);
    }

    /// <summary>不要這則草稿：刪掉（分身之後不會當成自己說過）。</summary>
    public async Task RejectAsync(int clientId, long id, CancellationToken ct)
    {
        var m = await OwnedAsync(clientId, id, ct);
        if (m.OutboundState is not (OutboundState.Draft or OutboundState.Pending)) throw new StageException(409, "not_draft", "這則已經處理過了");
        db.StageMessages.Remove(m);
        await db.SaveChangesAsync(ct);
        store.Pulse(m.StageId);
    }
}
