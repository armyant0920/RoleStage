using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

/// <summary>操作失敗的原因（給 API 轉成 problem+json，給頁面顯示）。</summary>
public sealed class StageException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public sealed record HumanInput(string ExternalId, string Name, string? Identity = null);

/// <summary>場景設定（成品的開新聊天室／場景設定對話框）。</summary>
public sealed class StageSetup
{
    public string Name { get; set; } = "";
    public string Topic { get; set; } = "";
    /// <summary>主持方旁觀（不在場）。</summary>
    public bool Spectate { get; set; }
    /// <summary>你在場景中的稱呼與身分（旁觀時不送給角色）。</summary>
    public string HostName { get; set; } = "";
    public string HostAs { get; set; } = "";
    public List<int> RoleIds { get; set; } = [];
    public List<SetupDoc> Docs { get; set; } = [];
    /// <summary>私下交代：角色編號 → 內容。</summary>
    public Dictionary<int, string> Briefs { get; set; } = [];
    public int MaxTurns { get; set; } = 8;
    public int QuietSec { get; set; } = 4;
    public StagePacing Pacing { get; set; }
    public bool ThinkLite { get; set; }
    public bool ThoughtsOn { get; set; } = true;
    public int LimitMin { get; set; }
    public string Goal { get; set; } = "";
    public bool GoalAuto { get; set; }
    public int? ProviderId { get; set; }
}

public sealed class SetupDoc
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public bool All { get; set; } = true;
    public List<int> Vis { get; set; } = [];
    /// <summary>附圖（上傳後拿到的編號，最多 4 張）。</summary>
    public List<long> Imgs { get; set; } = [];
}

/// <summary>場次的建立、設定與訊息。API 與主持頁共用。</summary>
public sealed class StageService(RoleStageDb db, StageStore store, StageEngine engine, TimeProvider time)
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public static StageException NotFound() => new(404, "stage_not_found", "找不到這場對話");

    // ---------------- 附圖 ----------------

    /// <summary>上傳一張圖（data URL）。stageId 是 null 時先不屬於任何場次，用在之後才建立的場次。</summary>
    public async Task<StageImage> UploadImageAsync(int? stageId, string? dataUrl, CancellationToken ct)
    {
        var x = ImageStore.ParseDataUrl(dataUrl) ?? throw new StageException(400, "invalid_image", "圖片格式不正確（JPEG、PNG、WebP、GIF，3 MB 以內）");
        var img = new StageImage { StageId = stageId, MediaType = x.MediaType, Data = x.Data, CreatedAt = Now };
        db.StageImages.Add(img);
        await db.SaveChangesAsync(ct);
        return img;
    }

    /// <summary>
    /// 把圖片用在這一場：還沒有場次的拿過來，別的場次的（例如另存新場次）複製一份；找不到的略過。傳回實際用到的編號。
    /// </summary>
    public async Task<List<long>> ClaimImagesAsync(int stageId, IEnumerable<long> ids, int max, CancellationToken ct)
    {
        var want = ids.Distinct().Take(max).ToList();
        if (want.Count == 0) return [];
        var rows = await db.StageImages.Where(i => want.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        var outIds = new List<long>();
        foreach (var id in want)
        {
            if (!rows.TryGetValue(id, out var img)) continue;
            if (img.StageId == null) img.StageId = stageId;
            else if (img.StageId != stageId)
            {
                var copy = new StageImage { StageId = stageId, MediaType = img.MediaType, Data = img.Data, CreatedAt = Now };
                db.StageImages.Add(copy);
                await db.SaveChangesAsync(ct);
                outIds.Add(copy.Id);
                continue;
            }
            outIds.Add(id);
        }
        await db.SaveChangesAsync(ct);
        return outIds;
    }

    /// <summary>主持頁與場景設定裡代表「你」（管理員或主持人）的真人編號。</summary>
    public const string HostHumanId = "host";

    /// <summary>
    /// 套用場景設定。新場次：建立後回傳；既有場次：更新，並以只有主持人看得到的系統訊息記下改了什麼（成品的 saveRoomDlg）。
    /// </summary>
    public async Task<Stage> ApplySetupAsync(Stage? s, StageSetup d, CancellationToken ct)
    {
        var name = TextUtil.Clip((d.Name ?? "").Trim(), 100);
        if (name.Length == 0) throw new StageException(400, "name_required", "請輸入名稱");
        // 接在外部平台的場次：角色的加入與移出在平台上做（機器人要跟著進出群組），這裡維持原本的角色
        if (s != null && s.Channel != StageChannel.None) d.RoleIds = s.Roles.OrderBy(r => r.Position).Select(r => r.RoleId).ToList();
        var want = d.RoleIds.Distinct().ToList();
        var known = await db.Roles.Where(r => want.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct);
        want = want.Where(known.Contains).ToList();
        if (want.Count == 0) throw new StageException(400, "roles_required", "至少選一個角色");
        if (d.ProviderId != null && !await db.AiProviders.AnyAsync(p => p.Id == d.ProviderId, ct)) d.ProviderId = null;
        var srcDocs = d.Docs.Where(x => (x.Title ?? "").Trim().Length > 0 || (x.Text ?? "").Trim().Length > 0 || x.Imgs.Count > 0).Take(12).ToList();
        var docs = srcDocs
            .Select((x, i) => new StageDocument
            {
                Title = TextUtil.Clip((x.Title ?? "").Trim() is { Length: > 0 } t ? t : "資料", 60), Text = TextUtil.Clip(x.Text ?? "", 20000), VisibleToAll = x.All,
                VisibleRoleIds = x.All ? "" : string.Join(",", x.Vis.Where(want.Contains).Distinct()), Position = i,
            }).ToList();
        var msgs = new List<string>();
        var isNew = s == null;
        if (s == null)
        {
            s = await CreateAsync(null, name, d.Topic, null, want, ct);
            s.HostExternalId = HostHumanId;
        }
        else
        {
            var added = want.Where(id => s.Roles.All(r => r.RoleId != id)).ToList();
            var gone = s.Roles.Where(r => !want.Contains(r.RoleId)).ToList();
            foreach (var r in gone) { s.Roles.Remove(r); db.StageRoles.Remove(r); msgs.Add(r.Role.Name + " 離開了對話"); }
            foreach (var id in added) { await AddRoleAsync(s, id, announce: false, ct); msgs.Add(s.Roles.First(r => r.RoleId == id).Role.Name + " 加入了對話"); }
            if (name != s.Name) msgs.Add("名稱改為「" + name + "」");
        }
        var host = s.Humans.FirstOrDefault(h => h.ExternalId == (s.HostExternalId ?? HostHumanId)) ?? s.Humans.FirstOrDefault(h => h.ExternalId == HostHumanId);
        string Pub() => string.Join("\u0001", s.Topic, host?.Name ?? "", host?.Identity ?? "", s.Spectate);
        string Sig() => string.Join("\u0001", s.Documents.OrderBy(x => x.Position).Select(x => x.Title + "\u0002" + x.Text + "\u0002" + x.VisibleToAll + "\u0002" + x.VisibleRoleIds + "\u0002" + x.ImageIds));
        var before = Pub();
        var beforeDocs = Sig();
        var limitChanged = !isNew && d.LimitMin != s.LimitMinutes;
        s.Name = name;
        s.Topic = (d.Topic ?? "").Trim();
        s.Spectate = d.Spectate;
        s.MaxTurns = Math.Clamp(d.MaxTurns, 1, 40);
        s.QuietSeconds = Math.Clamp(d.QuietSec, 0, 60);
        s.Pacing = Enum.IsDefined(d.Pacing) ? d.Pacing : StagePacing.Fast;
        s.ThinkLite = d.ThinkLite;
        s.ThoughtsOn = d.ThoughtsOn;
        s.LimitMinutes = Math.Clamp(d.LimitMin, 0, 240);
        var goal = TextUtil.Clip((d.Goal ?? "").Trim(), 2000);
        if (goal != s.Goal) s.GoalState = null;
        s.Goal = goal;
        s.GoalAuto = d.GoalAuto;
        s.AiProviderId = d.ProviderId;
        foreach (var r in s.Roles) r.Brief = TextUtil.Clip((d.Briefs.GetValueOrDefault(r.RoleId) ?? "").Trim(), 3000);
        // 你的稱呼與身分：旁觀時也保留（不送給角色）
        var hn = TextUtil.Clip((d.HostName ?? "").Trim(), 64);
        var ha = TextUtil.Clip((d.HostAs ?? "").Trim(), 300);
        if (host == null && (hn.Length > 0 || !s.Spectate))
        {
            host = new StageHuman { StageId = s.Id, ExternalId = HostHumanId, Name = hn.Length > 0 ? hn : "主持人", Identity = ha, CreatedAt = Now };
            s.Humans.Add(host);
            s.HostExternalId ??= HostHumanId;
        }
        else if (host != null)
        {
            host.Name = hn.Length > 0 ? hn : "主持人";
            host.Identity = ha;
        }
        for (var i = 0; i < docs.Count; i++) docs[i].ImageIds = ImageIdList.Join(await ClaimImagesAsync(s.Id, srcDocs[i].Imgs, 4, ct));
        db.StageDocuments.RemoveRange(s.Documents);
        s.Documents.Clear();
        foreach (var x in docs) { x.StageId = s.Id; s.Documents.Add(x); }
        if (!isNew)
        {
            if (Pub() != before) msgs.Add("場景設定已更新");
            if (Sig() != beforeDocs) msgs.Add("資料已更新");
            if (limitChanged)
            {
                s.StartedAt = null;
                msgs.Add(s.LimitMinutes > 0 ? "討論限時改為 " + s.LimitMinutes + " 分鐘，從下一次發言開始計時" : "取消時間限制");
            }
        }
        await SaveAsync(s, ct);
        if (isNew) msgs.Add("聊天室開啟，參與者：" + string.Join("、", s.Roles.OrderBy(r => r.Position).Select(r => r.Role.Name)));
        foreach (var m in msgs) await SysAsync(s.Id, m, ct);
        return s;
    }

    public async Task<Stage> GetAsync(int id, int? clientId, CancellationToken ct)
    {
        var s = await db.Stages.Include(x => x.Roles).ThenInclude(r => r.Role).Include(x => x.Humans).Include(x => x.Documents)
            .AsSplitQuery().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw NotFound();
        // 用戶端只能操作自己建立的場次；不透露別人的場次是否存在
        if (clientId != null && s.ClientId != clientId) throw NotFound();
        return s;
    }

    public async Task<Stage> CreateAsync(int? clientId, string name, string? topic, string? externalRef, IEnumerable<int> roleIds, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) name = "新的對話";
        if (externalRef != null && await db.Stages.AnyAsync(x => x.ClientId == clientId && x.ExternalRef == externalRef, ct))
            throw new StageException(409, "stage_exists", "這個 externalRef 已經有一場對話");
        var s = new Stage
        {
            ClientId = clientId, Name = TextUtil.Clip(name, 100), Topic = topic?.Trim() ?? "", ExternalRef = externalRef,
            CreatedAt = Now, UpdatedAt = Now,
        };
        db.Stages.Add(s);
        await db.SaveChangesAsync(ct);
        foreach (var rid in roleIds.Distinct()) await AddRoleAsync(s, rid, announce: false, ct);
        return s;
    }

    public async Task AddRoleAsync(Stage s, int roleId, bool announce, CancellationToken ct)
    {
        if (s.Roles.Any(r => r.RoleId == roleId)) return;
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct) ?? throw new StageException(404, "role_not_found", $"找不到角色 {roleId}");
        var sr = new StageRole { StageId = s.Id, RoleId = role.Id, Role = role, Position = s.Roles.Count == 0 ? 0 : s.Roles.Max(x => x.Position) + 1, JoinedAt = Now };
        s.Roles.Add(sr);
        Touch(s);
        await db.SaveChangesAsync(ct);
        if (announce) await SysAsync(s.Id, role.Name + " 加入了對話", ct);
    }

    public async Task RemoveRoleAsync(Stage s, int roleId, CancellationToken ct)
    {
        var sr = s.Roles.FirstOrDefault(r => r.RoleId == roleId) ?? throw new StageException(404, "role_not_in_stage", "這個角色不在這場對話中");
        s.Roles.Remove(sr);
        db.StageRoles.Remove(sr);
        Touch(s);
        await db.SaveChangesAsync(ct);
        await SysAsync(s.Id, sr.Role.Name + " 離開了對話", ct);
    }

    private void Touch(Stage s) => s.UpdatedAt = Now;

    public async Task SaveAsync(Stage s, CancellationToken ct)
    {
        Touch(s);
        await db.SaveChangesAsync(ct);
        store.Pulse(s.Id);
    }

    /// <summary>只有主持人看得到的系統訊息。</summary>
    public Task SysAsync(int stageId, string text, CancellationToken ct)
        => store.AddMessageAsync(db, new StageMessage { StageId = stageId, Kind = MessageKind.System, HostOnly = true, SpeakerName = "系統", Text = text }, ct);

    public async Task<StageHuman> UpsertHumanAsync(Stage s, HumanInput h, CancellationToken ct)
    {
        var ext = (h.ExternalId ?? "").Trim();
        if (ext.Length == 0) throw new StageException(400, "human_required", "需要真人的 externalId");
        var name = TextUtil.Clip((h.Name ?? "").Trim(), 64);
        var x = s.Humans.FirstOrDefault(y => y.ExternalId == ext);
        if (x == null)
        {
            x = new StageHuman { StageId = s.Id, ExternalId = TextUtil.Clip(ext, 100), Name = name.Length > 0 ? name : "使用者", CreatedAt = Now };
            s.Humans.Add(x);
        }
        else if (name.Length > 0)
        {
            x.Name = name;
        }
        x.Present = true;
        if (h.Identity != null) x.Identity = TextUtil.Clip(h.Identity.Trim(), 300);
        Touch(s);
        await db.SaveChangesAsync(ct);
        return x;
    }

    /// <summary>真人在公開面板上說話。重複的 externalId 只記一次（傳回 false）。</summary>
    /// <summary>真人說話。trigger=false 時只記下來，不開始輪流發言（例如代答第一次讀到的舊訊息）。</summary>
    public async Task<(StageMessage Message, bool Created)> PostHumanAsync(Stage s, HumanInput h, string text, string? externalId, CancellationToken ct, IEnumerable<long>? imageIds = null, bool trigger = true)
    {
        text = (text ?? "").Trim();
        var imgs = imageIds?.ToList() ?? [];
        if (text.Length == 0 && imgs.Count == 0) throw new StageException(400, "text_required", "訊息不能是空的");
        if (externalId != null)
        {
            var dup = await db.StageMessages.FirstOrDefaultAsync(m => m.StageId == s.Id && m.ExternalId == externalId, ct);
            if (dup != null) return (dup, false);
        }
        var human = await UpsertHumanAsync(s, h, ct);
        if (s.LimitMinutes > 0 && s.StartedAt == null) { s.StartedAt = Now; await db.SaveChangesAsync(ct); }
        var claimed = imgs.Count > 0 ? await ClaimImagesAsync(s.Id, imgs, 8, ct) : [];
        var m = await store.AddMessageAsync(db, new StageMessage
        {
            StageId = s.Id, Kind = MessageKind.Human, HumanId = human.Id, SpeakerName = human.Name, Text = TextUtil.Clip(text, 4000), ExternalId = externalId,
            ImageIds = claimed.Count > 0 ? ImageIdList.Join(claimed) : null,
        }, ct);
        if (s.Status == StageStatus.Open && trigger) engine.OnPublicInput(s.Id);
        return (m, true);
    }

    /// <summary>旁觀的場次沒有真人發言：限時從第一則旁白或代替角色發言開始計時。</summary>
    private async Task StartClockIfSpectateAsync(Stage s, CancellationToken ct)
    {
        if (s.Spectate && s.LimitMinutes > 0 && s.StartedAt == null) { s.StartedAt = Now; await db.SaveChangesAsync(ct); }
    }

    /// <summary>旁白（公開，不屬於任何人）。</summary>
    public async Task<StageMessage> NarrateAsync(Stage s, string text, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new StageException(400, "text_required", "旁白不能是空的");
        await StartClockIfSpectateAsync(s, ct);
        var m = await store.AddMessageAsync(db, new StageMessage { StageId = s.Id, Kind = MessageKind.Narration, SpeakerName = "旁白", Text = TextUtil.Clip(text, 4000) }, ct);
        if (s.Status == StageStatus.Open) engine.OnPublicInput(s.Id);
        return m;
    }

    /// <summary>主持人代替角色發言：其他人看不出是代打，角色之後也會當成自己說過的。</summary>
    public async Task<StageMessage> PuppetAsync(Stage s, int roleId, string text, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        var sr = s.Roles.FirstOrDefault(r => r.RoleId == roleId) ?? throw new StageException(404, "role_not_in_stage", "這個角色不在這場對話中");
        if (text.Length == 0) throw new StageException(400, "text_required", "訊息不能是空的");
        await StartClockIfSpectateAsync(s, ct);
        var m = await store.AddMessageAsync(db, new StageMessage
        {
            StageId = s.Id, Kind = MessageKind.Role, RoleId = roleId, SpeakerName = sr.Role.Name, Text = TextUtil.Clip(text, 1500), Puppet = true,
        }, ct);
        if (s.Status == StageStatus.Open) engine.OnPublicInput(s.Id);
        return m;
    }

    /// <summary>
    /// 收回訊息。收回前已經被問過的角色記得原文（在自己的私有區塊看到），其他角色只看到「收回了一則訊息」。
    /// </summary>
    public async Task RetractAsync(int stageId, StageMessage m, CancellationToken ct)
    {
        if (m.RetractedAt != null) return;
        var seen = await db.PromptLogs.Where(p => p.StageId == stageId && p.Purpose == PromptPurpose.Role && p.RoleId != null && p.CreatedAt > m.CreatedAt)
            .Select(p => p.RoleId!.Value).Distinct().ToListAsync(ct);
        m.RetractedAt = Now;
        m.RetractSeenBy = string.Join(",", seen);
        await db.SaveChangesAsync(ct);
        store.Pulse(stageId);
    }

    public async Task SetStatusAsync(Stage s, StageStatus status, CancellationToken ct)
    {
        if (s.Status == status) return;
        s.Status = status;
        if (status == StageStatus.Open) { s.StartedAt = null; }
        await SaveAsync(s, ct);
        if (status == StageStatus.Ended) engine.Pause(s.Id);
        await SysAsync(s.Id, status == StageStatus.Ended ? "對話已結束" : "重新開始對話", ct);
    }

    /// <summary>刪除就是真的刪：訊息、內心獨白、自評、送出紀錄一起刪除。</summary>
    public async Task DeleteAsync(Stage s, CancellationToken ct)
    {
        engine.Pause(s.Id);
        await db.PromptLogs.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        await db.Thoughts.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        await db.SelfChecks.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        await db.StageMessages.Where(p => p.StageId == s.Id).ExecuteDeleteAsync(ct);
        db.Stages.Remove(s);
        await db.SaveChangesAsync(ct);
        store.Pulse(s.Id);
    }
}
