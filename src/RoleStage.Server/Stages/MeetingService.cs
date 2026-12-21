using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Stages;

public sealed record MemoryDraft(int RoleId, string Name, string Text, string? Error);

public sealed record MemoryItem(int RoleId, string Text);

public sealed record MemorySaveResult(int Saved, int Condensed);

public sealed record ReportResult(long? Id, int RoleId, string Name, string Subject, string SubjectLabel, string Focus, string Text, string? Error, long? LogId, List<string> Leaks);

/// <summary>
/// 散會後的工作（成品的 genMemories、saveMemories、genReports）與角色的版本紀錄（snapshotRole）。
/// 每次呼叫 AI 都寫進送出紀錄並做洩漏檢查。
/// </summary>
public sealed class MeetingService(IServiceScopeFactory scopes, AiService ai, TimeProvider time)
{
    public const int MaxVersions = 10, MaxReports = 30, Parallel = 3;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>成品的 pool：最多同時 n 件。</summary>
    public static async Task<T[]> PoolAsync<T>(IReadOnlyList<Func<Task<T>>> jobs, int n)
    {
        var res = new T[jobs.Count];
        var next = -1;
        await Task.WhenAll(Enumerable.Range(0, Math.Min(Math.Max(1, n), Math.Max(1, jobs.Count))).Select(async _ =>
        {
            int k;
            while ((k = Interlocked.Increment(ref next)) < jobs.Count) res[k] = await jobs[k]();
        }));
        return res;
    }

    private async Task<StageSnapshot> SnapAsync(int stageId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        return await StageSnapshot.LoadAsync(db, stageId, Now, ct) ?? throw StageService.NotFound();
    }

    /// <summary>呼叫 AI 並寫一筆送出紀錄。傳回文字（失敗時是 null）、錯誤與紀錄編號。</summary>
    private async Task<(string? Text, string? Error, long LogId, List<string> Leaks)> AskAsync(
        StageSnapshot? s, int? roleId, PromptPurpose purpose, string prompt, string tier, CancellationToken ct, IReadOnlyList<long>? imageIds = null)
    {
        var sent = imageIds?.ToList() ?? [];
        var leaks = s != null && roleId != null ? LeakCheck.Find(prompt, roleId.Value, s, sent) : [];
        var started = Now;
        AiResult? r = null;
        string? err = null;
        List<AiImage> images;
        using (var scope0 = scopes.CreateScope()) images = await ImageStore.LoadAsync(scope0.ServiceProvider.GetRequiredService<RoleStageDb>(), sent, ct);
        try
        {
            try { r = await ai.CompleteAsync(s?.AiProviderId, new AiRequest(prompt, tier, null, images.Count > 0 ? images : null), ct); }
            catch (AiException e) when (images.Count > 0 && ImageStore.Rejected(e))
            {
                sent = [];
                r = await ai.CompleteAsync(s?.AiProviderId, new AiRequest(prompt, tier), ct);
            }
        }
        catch (AiException e) { err = e.Message; }
        var text = r?.Text.Trim();
        if (err == null && string.IsNullOrEmpty(text)) err = "回覆是空的";
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var log = new PromptLog
        {
            StageId = s?.Id, RoleId = roleId, Purpose = purpose, Prompt = prompt, Response = r?.Text, Leaks = string.Join("\n", leaks), Error = err,
            ProviderId = r?.ProviderId, Model = r?.Model, InputTokens = r?.InputTokens, OutputTokens = r?.OutputTokens,
            DurationMs = r?.DurationMs ?? (int)(Now - started).TotalMilliseconds, CreatedAt = started,
            ImageIds = sent.Count > 0 ? ImageIdList.Join(sent) : null,
            Summary = err == null ? purpose switch { PromptPurpose.Memory => "記憶草稿", PromptPurpose.Condense => "整理記憶", _ => "觀察報告" } : "失敗",
        };
        db.PromptLogs.Add(log);
        await db.SaveChangesAsync(ct);
        return (err == null ? text : null, err, log.Id, leaks);
    }

    // ---------------- 散會：記憶 ----------------

    /// <summary>每個角色以第一人稱寫下這場的重點（草稿，還沒寫進角色）。</summary>
    public async Task<List<MemoryDraft>> DraftMemoriesAsync(int stageId, IEnumerable<int> roleIds, CancellationToken ct)
    {
        var s = await SnapAsync(stageId, ct);
        var roles = roleIds.Distinct().Select(id => s.Role(id)).OfType<SRole>().ToList();
        var res = await PoolAsync(roles.Select(p => (Func<Task<MemoryDraft>>)(async () =>
        {
            var (text, err, _, _) = await AskAsync(s, p.Id, PromptPurpose.Memory, PromptBuilder.MemoryPrompt(s, p), "quick", ct);
            return new MemoryDraft(p.Id, p.Name, TextUtil.Clip(text ?? "", 400), err);
        })).ToList(), Parallel);
        return res.ToList();
    }

    /// <summary>
    /// 把記憶寫進角色：「【日期 場次名稱】內文」接在原本的記憶後面，寫入前存一版。
    /// 超過 700 字的再請 AI 整理（整理後比較短才採用，整理前也存一版）。
    /// </summary>
    public async Task<MemorySaveResult> SaveMemoriesAsync(int stageId, IEnumerable<MemoryItem> items, CancellationToken ct)
    {
        var s = await SnapAsync(stageId, ct);
        var todo = new List<int>();
        var upTo = s.Messages.Count > 0 ? s.Messages.Max(m => m.Seq) : 0;
        foreach (var it in items)
        {
            var text = (it.Text ?? "").Trim();
            if (text.Length == 0 || s.Role(it.RoleId) == null || todo.Contains(it.RoleId)) continue;
            if (await AppendMemoryAsync(s, it.RoleId, text, "散會寫入記憶前（" + s.Name + "）", upTo, ct)) todo.Add(it.RoleId);
        }
        var condensed = await PoolAsync(todo.Select(id => (Func<Task<bool>>)(() => CondenseAsync(s, id, ct))).ToList(), Parallel);
        return new MemorySaveResult(todo.Count, condensed.Count(x => x));
    }

    /// <summary>
    /// 「【日期 場次名稱】內文」接在角色原本的記憶後面（寫入前存一版），並記下這場的記憶寫到哪一則，
    /// 之後自動累積記憶就從那裡接著寫。
    /// </summary>
    private async Task<bool> AppendMemoryAsync(StageSnapshot s, int roleId, string text, string reason, int upToSeq, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, ct);
        if (role == null) return false;
        await scope.ServiceProvider.GetRequiredService<RoleLibrary>().SnapshotAsync(role, reason, ct);
        var d = time.GetLocalNow();
        role.Memory = (role.Memory.Length > 0 ? role.Memory + "\n" : "") + "【" + d.Year + "/" + d.Month + "/" + d.Day + " " + s.Name + "】" + TextUtil.Clip(text, 400);
        role.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        await db.StageRoles.Where(x => x.StageId == s.Id && x.RoleId == roleId && x.MemorySeq < upToSeq)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.MemorySeq, upToSeq), ct);
        return true;
    }

    // ---------------- 自動累積記憶 ----------------

    /// <summary>
    /// 角色把這場上次寫記憶之後的對話寫進記憶（散會記憶的同一套提示，只帶之後的訊息與內心想法）。
    /// 傳回 null 表示成功或沒有新對話；否則是失敗的原因。
    /// </summary>
    public async Task<string?> AutoMemoryAsync(int stageId, int roleId, int fromSeq, CancellationToken ct)
    {
        var s = await SnapAsync(stageId, ct);
        var p = s.Role(roleId);
        if (p == null) return null;
        var since = s.Messages.FirstOrDefault(m => m.Seq > fromSeq)?.At;
        if (since == null) return null;
        var upTo = s.Messages.Max(m => m.Seq);
        // 只帶上次寫記憶之後的對話；更早的已經在記憶裡
        s.Messages.RemoveAll(m => m.Seq <= fromSeq);
        s.Thoughts.RemoveAll(t => t.At < since);
        var (text, err, _, _) = await AskAsync(s, p.Id, PromptPurpose.Memory, PromptBuilder.MemoryPrompt(s, p), "quick", ct);
        if (string.IsNullOrEmpty(text)) return err ?? "回覆是空的";
        if (await AppendMemoryAsync(s, roleId, text, "自動累積記憶前（" + s.Name + "）", upTo, ct)) await CondenseAsync(s, roleId, ct);
        return null;
    }

    private async Task<bool> CondenseAsync(StageSnapshot s, int roleId, CancellationToken ct)
    {
        Role? role;
        using (var scope = scopes.CreateScope())
            role = await scope.ServiceProvider.GetRequiredService<RoleStageDb>().Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roleId, ct);
        if (role == null || role.Memory.Length <= PromptBuilder.MemoryMax) return false;
        // 整理記憶只用到這個角色自己的內容；不帶場次，以免洩漏檢查拿別的角色比對
        var (text, _, _, _) = await AskAsync(null, roleId, PromptPurpose.Condense, PromptBuilder.CondensePrompt(role.Name, role.Style, role.Memory), "default", ct);
        if (string.IsNullOrEmpty(text) || text.Length >= role.Memory.Length) return false;
        using var scope2 = scopes.CreateScope();
        var db = scope2.ServiceProvider.GetRequiredService<RoleStageDb>();
        var r = await db.Roles.FirstAsync(x => x.Id == roleId, ct);
        await scope2.ServiceProvider.GetRequiredService<RoleLibrary>().SnapshotAsync(r, "整理記憶前（未壓縮）", ct);
        r.Memory = TextUtil.Clip(text, 1200);
        r.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ---------------- 觀察報告 ----------------

    public static bool ValidSubject(StageSnapshot s, string subject)
        => subject == "all" || subject == "host"
           || (subject.StartsWith("human:", StringComparison.Ordinal) && s.Humans.Any(h => h.ExternalId == subject[6..]))
           || (subject.StartsWith("role:", StringComparison.Ordinal) && int.TryParse(subject[5..], out var id) && s.Role(id) != null);

    /// <summary>每位角色各寫一份，每份都是獨立的呼叫，只帶他自己看得到的內容。成功的存起來（每場最多 30 份）。</summary>
    public async Task<List<ReportResult>> GenerateReportsAsync(int stageId, IEnumerable<int> roleIds, string subject, string? focus, CancellationToken ct)
    {
        var s = await SnapAsync(stageId, ct);
        subject = (subject ?? "").Trim();
        if (!ValidSubject(s, subject)) throw new StageException(400, "invalid_subject", "觀察對象不正確");
        focus = TextUtil.Clip((focus ?? "").Trim(), 1000);
        var roles = roleIds.Distinct().Select(id => s.Role(id)).OfType<SRole>().ToList();
        if (roles.Count == 0) throw new StageException(400, "roles_required", "至少選一位角色");
        var label = PromptBuilder.SubjectLabel(s, subject);
        var max = AiService.ImageLimit(await ai.ResolveAsync(s.AiProviderId, ct));
        var res = await PoolAsync(roles.Select(p => (Func<Task<ReportResult>>)(async () =>
        {
            var att = PromptBuilder.CollectAtt(s, p.Id, max);
            var (text, err, logId, leaks) = await AskAsync(s, p.Id, PromptPurpose.Report, PromptBuilder.ReportPrompt(s, p, subject, focus, att), p.Tier, ct, att.Ids);
            return new ReportResult(null, p.Id, p.Name, subject, label, focus, TextUtil.Clip(text ?? "", 6000), err, logId, leaks);
        })).ToList(), Parallel);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var saved = new List<ReportResult>();
        foreach (var x in res)
        {
            if (x.Error != null) { saved.Add(x); continue; }
            var rep = new StageReport { StageId = stageId, RoleId = x.RoleId, RoleName = x.Name, Subject = subject, SubjectLabel = label, Focus = focus, Text = x.Text, CreatedAt = Now };
            db.StageReports.Add(rep);
            await db.SaveChangesAsync(ct);
            saved.Add(x with { Id = rep.Id });
        }
        var old = await db.StageReports.Where(r => r.StageId == stageId).OrderByDescending(r => r.Id).Skip(MaxReports).ToListAsync(ct);
        db.StageReports.RemoveRange(old);
        await db.SaveChangesAsync(ct);
        return saved;
    }

    public static string ReportsMarkdown(string stageName, IEnumerable<StageReport> reports)
        => "# 觀察報告：" + stageName + "\n\n" + string.Join("\n\n", reports.Select(x =>
            "## " + x.RoleName + " → " + x.SubjectLabel + "\n" + (x.Focus.Length > 0 ? "重點：" + x.Focus + "\n" : "") + "\n" + x.Text)) + "\n";
}
