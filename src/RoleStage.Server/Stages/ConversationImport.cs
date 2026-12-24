using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

/// <summary>分析結果裡的一位發言者（或角色包裡的一個角色），以及使用者選的處理方式。</summary>
public sealed class ConvRole
{
    /// <summary>new（新建）、host（當作主持人）、skip（不建立）、角色編號（整合進既有角色）、ow:角色編號（覆蓋既有角色）、
    /// use:角色編號（匯入場景檔時沿用既有角色，不改設定）。</summary>
    public string Action { get; set; } = "new";
    public string Name { get; set; } = "";
    public List<string> Labels { get; set; } = [];
    public string Tier { get; set; } = "default";
    public string Color { get; set; } = "";
    public string Persona { get; set; } = "";
    public string Skills { get; set; } = "";
    public string Style { get; set; } = "";
    public string Memory { get; set; } = "";
    /// <summary>角色包裡的 id（新建時沿用，角色庫已有則不用）。</summary>
    public string? SrcId { get; set; }
    /// <summary>檔案裡原本的名字（匯入場景檔時，場次用這個名字引用角色；畫面上可以改名）。</summary>
    public string? SrcName { get; set; }
    /// <summary>角色包或場景檔裡的標籤名稱（RoleStage 加的欄位）。新建、整合、覆蓋時貼上（只加不減），沿用時不動。</summary>
    public List<string> Tags { get; set; } = [];
}

/// <summary>整合後的設定（可以先由 AI 產生，再讓使用者修改）。</summary>
public sealed class ConvMerge
{
    public int RoleId { get; set; }
    public List<int> Idxs { get; set; } = [];
    public string Persona { get; set; } = "";
    public string Skills { get; set; } = "";
    public string Style { get; set; } = "";
    public string Memory { get; set; } = "";
    public List<string> NewAliases { get; set; } = [];
}

/// <summary>要放進新場次面板的一則訊息：idx 是發言者在 Roles 裡的位置；host 是主持人的發言。</summary>
public sealed class ConvMessage
{
    public int? Idx { get; set; }
    public bool Host { get; set; }
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class ConvCommitRequest
{
    /// <summary>true＝匯入角色包；false＝從對話紀錄建立。</summary>
    public bool Pk { get; set; }
    public string RoomName { get; set; } = "";
    public string Topic { get; set; } = "";
    public List<ConvRole> Roles { get; set; } = [];
    public List<ConvMerge> Merges { get; set; } = [];
    /// <summary>同時開一場，把原對話放進公開面板。</summary>
    public bool MakeRoom { get; set; }
    public List<ConvMessage> Messages { get; set; } = [];
    /// <summary>匯入場景檔或完整備份時的權杖（PendingImports）：角色處理完後接著匯入場次。</summary>
    public string? Scene { get; set; }
    /// <summary>代答的學習建議：寫入後標成已處理。</summary>
    public int? Suggestion { get; set; }
}

public sealed record ConvCommitResult(int Created, int Updated, int? StageId)
{
    /// <summary>每個角色（Roles 裡的位置）最後對應到的角色；不給用戶端。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Dictionary<int, Role> Targets { get; init; } = [];
    public int Reused { get; init; }
}

public sealed record MergeResult(string Persona, string Skills, string Style, string Memory, string Changes, string? Error, long LogId);

/// <summary>
/// 從對話紀錄建立角色與場次（成品的 convAnalyze、convNext、convCommit），以及逐一選擇處理方式的角色包匯入（openPkg）。
/// 解析對話（parseTranscript）在瀏覽器做，和成品同一份程式；這裡負責呼叫 AI 與寫入。
/// </summary>
public sealed class ConversationImport(RoleStageDb db, RoleLibrary lib, StageService stages, TagService tags, AiService ai, TimeProvider time)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private string Today() { var d = time.GetLocalNow(); return d.Year + "/" + d.Month + "/" + d.Day; }

    private async Task<(string? Text, string? Error, long LogId)> AskAsync(PromptPurpose purpose, string prompt, string tier, CancellationToken ct)
    {
        var started = Now;
        AiResult? r = null;
        string? err = null;
        try { r = await ai.CompleteAsync(null, new AiRequest(prompt, tier), ct); }
        catch (AiException e) { err = e.Message; }
        var log = new PromptLog
        {
            Purpose = purpose, Prompt = prompt, Response = r?.Text, Error = err, ProviderId = r?.ProviderId, Model = r?.Model, InputTokens = r?.InputTokens,
            OutputTokens = r?.OutputTokens, DurationMs = r?.DurationMs ?? (int)(Now - started).TotalMilliseconds, CreatedAt = started,
            Summary = err == null ? (purpose == PromptPurpose.Analyze ? "分析對話" : "整合角色") : "失敗",
        };
        db.PromptLogs.Add(log);
        await db.SaveChangesAsync(ct);
        return (r?.Text, err, log.Id);
    }

    /// <summary>分析對話（深思等級）。傳回原始回覆；角色的整理在瀏覽器做（成品的 cleanConv）。</summary>
    public async Task<(string? Raw, string? Error, long LogId)> AnalyzeAsync(string text, CancellationToken ct)
    {
        text ??= "";
        if (text.Trim().Length < 20) throw new StageException(400, "too_short", "對話太短，至少貼幾句來回。");
        var (raw, err, id) = await AskAsync(PromptPurpose.Analyze, PromptBuilder.ConversationPrompt(text), "complex", ct);
        if (err == null && TextUtil.ParseJson(raw) == null) err = "AI 的回覆不是有效的 JSON，請再試一次";
        return (raw, err, id);
    }

    /// <summary>把新的設定整合進既有角色（一般等級）。失敗時把新記憶接在原本設定後面，讓使用者手動調整。</summary>
    public async Task<MergeResult> MergeAsync(int roleId, List<PromptBuilder.RoleFields> srcs, List<string> lines, string roomName, bool pk, CancellationToken ct)
    {
        var role = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roleId, ct) ?? throw new StageException(404, "role_not_found", "找不到角色");
        var before = new PromptBuilder.RoleFields(role.Persona, role.Skills, role.Style, role.Memory);
        var prompt = PromptBuilder.MergePrompt(role.Name, before, srcs, lines.Take(40).Select(l => TextUtil.Clip(l.Replace('\n', ' '), 300)).ToList(), roomName, pk, Today());
        var (raw, err, id) = await AskAsync(PromptPurpose.Merge, prompt, "default", ct);
        var j = err == null ? TextUtil.ParseJson(raw) : null;
        if (err == null && j == null) err = "回覆不是有效的 JSON";
        if (j == null)
        {
            var mem = string.Join("\n", srcs.Select(x => pk ? x.Memory : "【" + Today() + " " + roomName + "】" + x.Memory).Where(x => x.Length > 0 && !x.EndsWith("】", StringComparison.Ordinal)));
            return new MergeResult(role.Persona, role.Skills, role.Style, (role.Memory.Length > 0 && mem.Length > 0 ? role.Memory + "\n" : role.Memory) + mem, "", err, id);
        }
        string S(string k, string old) => TextUtil.Flat(j[k]).Trim() is { Length: > 0 } v ? TextUtil.Clip(v, 2000) : old;
        return new MergeResult(S("persona", role.Persona), S("skills", role.Skills), S("style", role.Style), S("memory", role.Memory), TextUtil.Clip(TextUtil.Flat(j["changes"]).Trim(), 300), null, id);
    }

    /// <summary>寫入：新建、覆蓋、整合（寫入前存一版），需要時開一場並把原對話放進公開面板。</summary>
    public async Task<ConvCommitResult> CommitAsync(ConvCommitRequest req, CancellationToken ct)
    {
        var target = new Dictionary<int, Role>();
        async Task AddTagsAsync(int roleId, IEnumerable<string> names)
        {
            var ids = await tags.EnsureByNamesAsync(names, null, ct);
            if (ids.Count > 0) await tags.AddToRoleAsync(roleId, ids, ct);
        }
        int nNew = 0, nUp = 0;
        static string Norm(string t) => new string((t ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();
        static string Aliases(IEnumerable<string> xs, string name) => string.Join("\n", xs.Select(x => x.Trim()).Where(x => x.Length > 0 && Norm(x) != Norm(name)).DistinctBy(Norm).Take(20));
        var count = await db.Roles.CountAsync(ct);
        for (var i = 0; i < req.Roles.Count; i++)
        {
            var r = req.Roles[i];
            if (r.Action != "new" || r.Name.Trim().Length == 0) continue;
            var key = req.Pk && !string.IsNullOrWhiteSpace(r.SrcId) && !await db.Roles.AnyAsync(x => x.Key == r.SrcId, ct) ? TextUtil.Clip(r.SrcId!.Trim(), 64) : RoleLibrary.NewKey();
            var role = new Role
            {
                Key = key, Name = r.Name.Trim(), Color = System.Text.RegularExpressions.Regex.IsMatch(r.Color ?? "", "^#[0-9a-fA-F]{6}$") ? r.Color! : RoleLibrary.Colors[count++ % RoleLibrary.Colors.Length],
                Tier = r.Tier, Persona = r.Persona.Trim(), Skills = r.Skills.Trim(), Style = r.Style.Trim(), Memory = r.Memory.Trim(), Aliases = Aliases(r.Labels, r.Name),
            };
            await lib.SaveAsync(role, ct);
            await AddTagsAsync(role.Id, r.Tags);
            target[i] = role;
            nNew++;
        }
        for (var i = 0; i < req.Roles.Count; i++)
        {
            var r = req.Roles[i];
            if (!r.Action.StartsWith("ow:", StringComparison.Ordinal) || !int.TryParse(r.Action[3..], out var rid)) continue;
            var role = await db.Roles.FirstOrDefaultAsync(x => x.Id == rid, ct);
            if (role == null) continue;
            await lib.SnapshotAsync(role, "覆蓋前（匯入角色）", ct);
            (role.Persona, role.Skills, role.Style, role.Memory) = (r.Persona.Trim(), r.Skills.Trim(), r.Style.Trim(), r.Memory.Trim());
            role.Aliases = Aliases(role.AliasList().Concat(r.Labels), role.Name);
            await lib.SaveAsync(role, ct);
            await AddTagsAsync(role.Id, r.Tags);
            target[i] = role;
            nUp++;
        }
        var reused = 0;
        for (var i = 0; i < req.Roles.Count; i++)
        {
            var r = req.Roles[i];
            if (!r.Action.StartsWith("use:", StringComparison.Ordinal) || !int.TryParse(r.Action[4..], out var rid)) continue;
            if (await db.Roles.FirstOrDefaultAsync(x => x.Id == rid, ct) is { } role) { target[i] = role; reused++; }
        }
        foreach (var m in req.Merges)
        {
            var role = await db.Roles.FirstOrDefaultAsync(x => x.Id == m.RoleId, ct);
            if (role == null) continue;
            await lib.SnapshotAsync(role, "整合前（" + (req.Pk ? "匯入角色" : "對話「" + req.RoomName + "」") + "）", ct);
            (role.Persona, role.Skills, role.Style, role.Memory) = (m.Persona.Trim(), m.Skills.Trim(), m.Style.Trim(), m.Memory.Trim());
            role.Aliases = Aliases(role.AliasList().Concat(m.NewAliases), role.Name);
            await lib.SaveAsync(role, ct);
            foreach (var i in m.Idxs) target[i] = role;
            await AddTagsAsync(role.Id, m.Idxs.Where(i => i >= 0 && i < req.Roles.Count).SelectMany(i => req.Roles[i].Tags));
            nUp++;
        }
        int? stageId = null;
        if (req.MakeRoom && !req.Pk)
        {
            var ids = target.Values.Select(r => r.Id).Distinct().ToList();
            var s = await stages.CreateAsync(null, req.RoomName.Trim().Length > 0 ? req.RoomName : "匯入的對話", req.Topic, null, ids, ct);
            s.HostExternalId = StageService.HostHumanId;
            var host = new StageHuman { StageId = s.Id, ExternalId = StageService.HostHumanId, Name = "主持人", CreatedAt = Now };
            s.Humans.Add(host);
            await stages.SaveAsync(s, ct);
            // 不是角色的發言者（略過的人）：記成不在場的真人，名字照紀錄
            var others = new Dictionary<string, StageHuman>();
            StageHuman Other(string name)
            {
                if (!others.TryGetValue(name, out var h))
                {
                    h = new StageHuman { StageId = s.Id, ExternalId = TextUtil.Clip("ext:" + name, 100), Name = TextUtil.Clip(name.Length > 0 ? name : "其他人", 64), Present = false, CreatedAt = Now };
                    others[name] = h;
                    s.Humans.Add(h);
                }
                return h;
            }
            foreach (var m in req.Messages.Where(m => m.Idx != null && !m.Host && !target.ContainsKey(m.Idx.Value))) Other(m.Name);
            await db.SaveChangesAsync(ct);
            var t = Now;
            var seq = await db.StageMessages.Where(x => x.StageId == s.Id).MaxAsync(x => (int?)x.Seq, ct) ?? 0;
            void Add(StageMessage m) { m.StageId = s.Id; m.Seq = ++seq; m.CreatedAt = t; t = t.AddMilliseconds(1); db.StageMessages.Add(m); }
            var msgs = req.Messages.Where(m => (m.Text ?? "").Trim().Length > 0).Take(20000).ToList();
            Add(new StageMessage { Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統", Text = "以下是匯入的對話紀錄，共 " + msgs.Count + " 則" });
            foreach (var m in msgs)
            {
                var text = TextUtil.Clip(m.Text.Trim(), 4000);
                if (m.Host) Add(new StageMessage { Kind = MessageKind.Human, HumanId = host.Id, SpeakerName = host.Name, Text = text });
                else if (m.Idx != null && target.TryGetValue(m.Idx.Value, out var role)) Add(new StageMessage { Kind = MessageKind.Role, RoleId = role.Id, SpeakerName = role.Name, Text = text });
                else { var h = Other(m.Name); Add(new StageMessage { Kind = MessageKind.Human, HumanId = h.Id, SpeakerName = h.Name, Text = text }); }
            }
            Add(new StageMessage { Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統", Text = "匯入的紀錄到此為止。主持人可以發言，或按「繼續」讓大家接著聊" });
            await db.SaveChangesAsync(ct);
            stageId = s.Id;
        }
        return new ConvCommitResult(nNew, nUp, stageId) { Targets = target, Reused = reused };
    }
}
