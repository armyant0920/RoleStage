using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;
using RoleStage.Server.Engine;
using RoleStage.Server.Platforms;
using RoleStage.Server.Relay;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Social;

public sealed record SocialPostInput(string? Code, string? Author, string? Text, string? At, string? Thread = null, string? Quote = null, string? Stats = null, int Media = 0);
public sealed record SocialProfileInput(string? Handle, string? Name = null, string? Bio = null, string? Followers = null, bool IsMe = false);
public sealed record SocialNoticeInput(string? Actor, string? Text, string? Post = null, string? At = null, string? Section = null);

/// <summary>擴充功能讀到的一頁：page 是 feed、post、profile、activity 或 other。</summary>
public sealed record SocialIngestRequest(string? Platform, string? Page, string? Agent, List<SocialPostInput>? Posts, SocialProfileInput? Profile, List<SocialNoticeInput>? Notices);

public sealed record SocialAccountState(string Handle, bool Tracked, bool IsMe, int Posts, string? RoleName);

/// <summary>Posts：這次收到幾篇；NewPosts：其中第一次看到的；Account：個人頁的那個帳號；Tracked：追蹤中的帳號。</summary>
public sealed record SocialIngestResult(int Posts, int NewPosts, int Notices, SocialAccountState? Account, List<SocialAccountState> Tracked, string AgentVersion);

public sealed record SocialAccountRequest(string? Platform, string? Handle, bool? Tracked, bool? IsMe);

/// <summary>
/// 社群平台（Threads 等）：擴充功能把畫面上看到的貼文、個人頁、動態送來，這裡存成帳號與貼文；
/// 使用者在管理頁設定追蹤的帳號、哪個是自己、對應到哪個角色，並做趨勢分析、預演與學習。
/// 只存使用者自己瀏覽時畫面上出現的內容；擴充功能不會自己去開別的頁面。
/// </summary>
public sealed partial class SocialService(RoleStageDb db, AiService ai, RoleLibrary lib, TimeProvider time)
{
    /// <summary>沒追蹤、也不是自己的帳號的貼文，最後看到超過幾天就刪掉。</summary>
    public const int KeepDays = 60;
    /// <summary>趨勢分析最多帶幾篇、幾個字。</summary>
    public const int TrendPosts = 300;
    public const int TrendChars = 60_000;
    /// <summary>Threads 一篇最多 500 字。</summary>
    public const int PostLimit = 500;

    private static DateTime _lastPrune = DateTime.MinValue;
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")] private static partial Regex CodeText();
    [GeneratedRegex(@"^[A-Za-z0-9._]{1,64}$")] private static partial Regex HandleText();

    public static string? Code(string? s) => s is { } v && CodeText().IsMatch(v.Trim()) ? v.Trim() : null;
    public static string? Handle(string? s) => s?.Trim().TrimStart('@') is { } v && HandleText().IsMatch(v) ? v : null;

    /// <summary>可以收資料的社群平台。</summary>
    public static PlatformInfo Platform(string? key)
        => PlatformCatalog.Get(key) is { Kind: PlatformKind.Social, Available: true } p ? p
            : throw new StageException(400, "bad_platform", "不支援的社群平台：" + key);

    private static DateTime? ParseTime(string? s)
        => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) && d.Year > 2000 ? d.UtcDateTime : null;

    private static string Clean(string? s, int max) => TextUtil.Clip((s ?? "").Replace("\r", "").Trim(), max);

    /// <summary>最後連線的時間與擴充功能的說明（平台總覽用）。</summary>
    public static string SeenKey(int clientId, string platform) => "social-seen:" + clientId + ":" + platform;

    private async Task<SocialAccount> AccountAsync(int cid, string platform, string handle, Dictionary<string, SocialAccount> cache, CancellationToken ct)
    {
        var norm = SocialAccount.Norm(handle);
        if (cache.TryGetValue(norm, out var a)) return a;
        a = await db.SocialAccounts.FirstOrDefaultAsync(x => x.ClientId == cid && x.Platform == platform && x.HandleNorm == norm, ct);
        if (a == null)
        {
            a = new SocialAccount { ClientId = cid, Platform = platform, Handle = handle, HandleNorm = norm, FirstSeenAt = Now, LastSeenAt = Now };
            db.SocialAccounts.Add(a);
        }
        cache[norm] = a;
        return a;
    }

    public async Task<SocialIngestResult> IngestAsync(int cid, SocialIngestRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform).Key;
        var page = req.Page is "feed" or "post" or "profile" or "activity" ? req.Page : "other";
        var now = Now;
        var accounts = new Dictionary<string, SocialAccount>();
        SocialAccount? shown = null;

        if (req.Profile is { } prof && Handle(prof.Handle) is { } ph)
        {
            shown = await AccountAsync(cid, platform, ph, accounts, ct);
            shown.Handle = ph;
            if (!string.IsNullOrWhiteSpace(prof.Name)) shown.DisplayName = Clean(prof.Name, 100);
            shown.Bio = Clean(prof.Bio, 1000);
            if (!string.IsNullOrWhiteSpace(prof.Followers)) shown.Followers = Clean(prof.Followers, 40);
            shown.ProfileAt = now;
            shown.LastSeenAt = now;
            if (prof.IsMe && !shown.IsMe) await MarkMeAsync(cid, platform, shown, ct);
        }

        var inputs = (req.Posts ?? []).Take(100)
            .Select(p => (Code: Code(p.Code), Author: Handle(p.Author), P: p))
            .Where(x => x.Code != null && x.Author != null)
            .DistinctBy(x => x.Code).ToList();
        var codes = inputs.Select(x => x.Code!).ToList();
        var existing = await db.SocialPosts.Where(x => x.ClientId == cid && x.Platform == platform && codes.Contains(x.Code)).ToDictionaryAsync(x => x.Code, ct);
        var fresh = 0;
        foreach (var (code, author, p) in inputs)
        {
            var text = Clean(p.Text, SocialPost.MaxText);
            if (!existing.TryGetValue(code!, out var post))
            {
                post = new SocialPost { ClientId = cid, Platform = platform, Code = code!, FirstSeenAt = now, Source = page };
                db.SocialPosts.Add(post);
                existing[code!] = post;
                fresh++;
            }
            post.AuthorHandle = author!;
            post.AuthorNorm = SocialAccount.Norm(author);
            // 動態頁、列表上只顯示開頭的話，不要蓋掉已經存的完整內容
            var cut = text.TrimEnd('…', '.', ' ');
            if (text.Length > 0 && !(post.Text.Length > text.Length && post.Text.StartsWith(cut, StringComparison.Ordinal))) post.Text = text;
            post.PostedAt = ParseTime(p.At) ?? post.PostedAt;
            if (Code(p.Thread) is { } th && th != code) post.ThreadCode = th;
            if (Code(p.Quote) is { } q && q != code) post.QuoteCode = q;
            if (!string.IsNullOrWhiteSpace(p.Stats)) post.Stats = Clean(p.Stats, 100);
            post.Media = Math.Clamp(p.Media, 0, 50);
            post.LastSeenAt = now;
            (await AccountAsync(cid, platform, author!, accounts, ct)).LastSeenAt = now;
        }

        var notices = 0;
        foreach (var n in (req.Notices ?? []).Take(100))
        {
            var actor = Handle(n.Actor) ?? "";
            var text = Clean(n.Text, 1000);
            if (actor.Length == 0 && text.Length == 0) continue;
            var post = Code(n.Post);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actor + "\n" + post + "\n" + n.At + "\n" + text))).ToLowerInvariant();
            if (await db.SocialNotices.AnyAsync(x => x.ClientId == cid && x.Platform == platform && x.Key == key, ct)
                || db.SocialNotices.Local.Any(x => x.ClientId == cid && x.Key == key)) continue;
            db.SocialNotices.Add(new SocialNotice
            {
                ClientId = cid, Platform = platform, Key = key, ActorHandle = actor, Text = text, PostCode = post,
                Section = Clean(n.Section, 40), At = ParseTime(n.At), SeenAt = now,
            });
            notices++;
        }

        var seen = await db.AppSettings.FirstOrDefaultAsync(x => x.Key == SeenKey(cid, platform), ct);
        if (seen == null) db.AppSettings.Add(seen = new AppSetting { Key = SeenKey(cid, platform) });
        seen.Value = TextUtil.Clip(now.ToString("o") + "|" + Clean(req.Agent, 200), 400);

        await db.SaveChangesAsync(ct);
        await PruneAsync(ct);
        return new SocialIngestResult(inputs.Count, fresh, notices, shown == null ? null : await StateAsync(shown, ct), await TrackedAsync(cid, platform, ct), RelayService.AgentVersion);
    }

    /// <summary>刪掉沒追蹤、也不是自己的帳號、很久沒再看到的貼文（每小時最多做一次）。</summary>
    private async Task PruneAsync(CancellationToken ct)
    {
        if ((Now - _lastPrune).TotalHours < 1) return;
        _lastPrune = Now;
        var before = Now.AddDays(-KeepDays);
        var keep = db.SocialAccounts.Where(a => a.Tracked || a.IsMe || a.RoleId != null);
        await db.SocialPosts.Where(p => p.LastSeenAt < before
            && !keep.Any(a => a.ClientId == p.ClientId && a.Platform == p.Platform && a.HandleNorm == p.AuthorNorm)).ExecuteDeleteAsync(ct);
        await db.SocialNotices.Where(n => n.SeenAt < before).ExecuteDeleteAsync(ct);
    }

    private async Task MarkMeAsync(int cid, string platform, SocialAccount me, CancellationToken ct)
    {
        foreach (var other in await db.SocialAccounts.Where(x => x.ClientId == cid && x.Platform == platform && x.IsMe && x.Id != me.Id).ToListAsync(ct)) other.IsMe = false;
        me.IsMe = true;
    }

    private async Task<SocialAccountState> StateAsync(SocialAccount a, CancellationToken ct)
    {
        var posts = a.Id == 0 ? 0 : await db.SocialPosts.CountAsync(p => p.ClientId == a.ClientId && p.Platform == a.Platform && p.AuthorNorm == a.HandleNorm, ct);
        var role = a.RoleId is int rid ? await db.Roles.Where(r => r.Id == rid).Select(r => r.Name).FirstOrDefaultAsync(ct) : null;
        return new SocialAccountState(a.Handle, a.Tracked, a.IsMe, posts, role);
    }

    public async Task<List<SocialAccountState>> TrackedAsync(int cid, string platform, CancellationToken ct)
    {
        var list = await db.SocialAccounts.AsNoTracking().Where(a => a.ClientId == cid && a.Platform == platform && (a.Tracked || a.IsMe))
            .OrderByDescending(a => a.IsMe).ThenBy(a => a.HandleNorm).Take(50).ToListAsync(ct);
        var result = new List<SocialAccountState>();
        foreach (var a in list) result.Add(await StateAsync(a, ct));
        return result;
    }

    /// <summary>設定追蹤、是不是自己（擴充功能的面板與管理頁用）。</summary>
    public async Task<SocialAccountState> SetAccountAsync(int cid, SocialAccountRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform).Key;
        var h = Handle(req.Handle) ?? throw new StageException(400, "bad_handle", "帳號格式不正確");
        var a = await AccountAsync(cid, platform, h, [], ct);
        if (req.Tracked is bool t) a.Tracked = t;
        if (req.IsMe == true) await MarkMeAsync(cid, platform, a, ct);
        else if (req.IsMe == false) a.IsMe = false;
        await db.SaveChangesAsync(ct);
        return await StateAsync(a, ct);
    }

    // ---------------------------------------------------------------- 趨勢、預演、學習

    private static string Stamp(DateTime? t) => t is DateTime d ? d.ToString("yyyy-MM-dd HH:mm") + " UTC" : "時間不明";

    private static string Line(SocialPost p)
        => "@" + p.AuthorHandle + "（" + Stamp(p.PostedAt) + (p.Stats.Length > 0 ? "，" + p.Stats : "") + (p.Media > 0 ? "，附 " + p.Media + " 張圖或影片" : "") + "）："
           + p.Text.Replace("\n", " ");

    private async Task<(string? Text, string? Error, long LogId)> AskAsync(PromptPurpose purpose, string prompt, string tier, int? roleId, string summary, CancellationToken ct)
    {
        var started = Now;
        AiResult? r = null;
        string? err = null;
        try { r = await ai.CompleteAsync(null, new AiRequest(prompt, tier), ct); }
        catch (AiException e) { err = e.Message; }
        var log = new PromptLog
        {
            Purpose = purpose, RoleId = roleId, Prompt = prompt, Response = r?.Text, Error = err, ProviderId = r?.ProviderId, Model = r?.Model,
            InputTokens = r?.InputTokens, OutputTokens = r?.OutputTokens, DurationMs = r?.DurationMs ?? (int)(Now - started).TotalMilliseconds,
            CreatedAt = started, Summary = err == null ? summary : "失敗",
        };
        db.PromptLogs.Add(log);
        await db.SaveChangesAsync(ct);
        return (r?.Text, err, log.Id);
    }

    /// <summary>趨勢分析的材料：追蹤的帳號（沒有追蹤任何帳號時用全部看過的）最近 days 天的貼文，新的在前，最多 TrendPosts 篇。</summary>
    public async Task<(List<SocialPost> Posts, string Scope)> TrendMaterialAsync(int cid, string platform, int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 60);
        var since = Now.AddDays(-days);
        var tracked = await db.SocialAccounts.AsNoTracking().Where(a => a.ClientId == cid && a.Platform == platform && a.Tracked).Select(a => a.HandleNorm).ToListAsync(ct);
        var q = db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == platform && (p.PostedAt ?? p.FirstSeenAt) >= since && p.Text != "");
        if (tracked.Count > 0) q = q.Where(p => tracked.Contains(p.AuthorNorm));
        var posts = await q.OrderByDescending(p => p.PostedAt ?? p.FirstSeenAt).Take(TrendPosts).ToListAsync(ct);
        var who = tracked.Count > 0 ? "追蹤的 " + tracked.Count + " 個帳號" : "看過的所有帳號（還沒有追蹤任何帳號）";
        return (posts, who + "，最近 " + days + " 天 " + posts.Count + " 篇");
    }

    public static string TrendPrompt(string platformName, IEnumerable<SocialPost> posts)
    {
        var sb = new StringBuilder();
        sb.Append("你是社群觀察助理。以下是 ").Append(platformName).Append(" 上幾個帳號最近的貼文與留言（含時間與互動數）。請用繁體中文（台灣用語）整理：\n")
          .Append("1. 最近的主要話題（每個話題一兩句，註明是哪些帳號在談）\n")
          .Append("2. 各帳號的近況與發文風格（長短、語氣、表情符號、標籤、常發文的時段）\n")
          .Append("3. 互動特別多的貼文有什麼共同點\n")
          .Append("4. 如果要在這個圈子發文，可以切入的點（3 到 5 個）\n")
          .Append("只根據下面的貼文，不知道的就說不知道，不要編造。直接寫整理的內容，不要開場白。\n\n【貼文】\n");
        var used = 0;
        foreach (var p in posts)
        {
            var line = Line(p) + "\n";
            if (used + line.Length > TrendChars) break;
            sb.Append(line);
            used += line.Length;
        }
        return sb.ToString();
    }

    public async Task<SocialTrend> AnalyzeTrendAsync(int cid, string platform, int days, CancellationToken ct)
    {
        var info = Platform(platform);
        var (posts, scope) = await TrendMaterialAsync(cid, info.Key, days, ct);
        if (posts.Count == 0) throw new StageException(400, "no_posts", "這段期間沒有讀到貼文：先在擴充功能打開的 " + info.Name + " 瀏覽追蹤的帳號。");
        var (text, err, logId) = await AskAsync(PromptPurpose.Trend, TrendPrompt(info.Name, posts), "complex", null, "趨勢分析", ct);
        if (err != null || string.IsNullOrWhiteSpace(text)) throw new StageException(502, "trend_failed", "趨勢分析失敗：" + (err ?? "沒有回覆"));
        var t = new SocialTrend { ClientId = cid, Platform = info.Key, Scope = TextUtil.Clip(scope, 300), Text = text.Trim(), LogId = logId, CreatedAt = Now };
        db.SocialTrends.Add(t);
        await db.SaveChangesAsync(ct);
        // 只留最近 20 份
        var old = await db.SocialTrends.Where(x => x.ClientId == cid && x.Platform == info.Key).OrderByDescending(x => x.CreatedAt).Skip(20).Select(x => x.Id).ToListAsync(ct);
        if (old.Count > 0) await db.SocialTrends.Where(x => old.Contains(x.Id)).ExecuteDeleteAsync(ct);
        return t;
    }

    /// <summary>角色在這個平台的設定（人格、知識、說話習慣加上該平台的習慣、記憶）。</summary>
    private async Task<string> RoleBlockAsync(Role r, PlatformInfo info, CancellationToken ct)
    {
        var habit = await db.RolePlatformHabits.AsNoTracking().Where(h => h.RoleId == r.Id && h.Platform == info.Key).Select(h => h.Text).FirstOrDefaultAsync(ct);
        var style = string.IsNullOrWhiteSpace(habit) ? r.Style : StageEngine.PlatformStyle(r.Style, info.Name, habit);
        var sb = new StringBuilder();
        sb.Append("名字：").Append(r.Name).Append('\n');
        if (r.Persona.Length > 0) sb.Append("人格與背景：").Append(r.Persona).Append('\n');
        if (r.Skills.Length > 0) sb.Append("知識與技能：").Append(r.Skills).Append('\n');
        if (style.Length > 0) sb.Append("說話習慣：").Append(style).Append('\n');
        if (r.Memory.Length > 0) sb.Append("記憶：").Append(r.Memory).Append('\n');
        return sb.ToString();
    }

    /// <summary>角色自己在這個平台最近的貼文（對應到這個角色的帳號），給模型參考語氣。</summary>
    private async Task<List<SocialPost>> OwnPostsAsync(int cid, string platform, int roleId, CancellationToken ct)
    {
        var handles = await db.SocialAccounts.AsNoTracking().Where(a => a.ClientId == cid && a.Platform == platform && a.RoleId == roleId).Select(a => a.HandleNorm).ToListAsync(ct);
        if (handles.Count == 0) return [];
        return await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == platform && handles.Contains(p.AuthorNorm) && p.Text != "")
            .OrderByDescending(p => p.PostedAt ?? p.FirstSeenAt).Take(15).ToListAsync(ct);
    }

    /// <summary>模型的回覆整理成可以貼的內容：去掉前後的引號與說明，不超過平台的字數。</summary>
    public static string CleanDraft(string raw)
    {
        var t = raw.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal)) t = t.Trim('`').Trim();
        if (t.Length >= 2 && (t[0], t[^1]) is ('「', '」') or ('"', '"') or ('“', '”')) t = t[1..^1].Trim();
        return TextUtil.Clip(t, PostLimit);
    }

    public static string RehearsePrompt(string platformName, string roleBlock, IReadOnlyList<SocialPost> own, string? trend, string? topic, SocialPost? target, IReadOnlyList<SocialPost> replies)
    {
        var sb = new StringBuilder();
        sb.Append("你要扮演下面這個角色，").Append(target == null ? "在 " + platformName + " 上自己發一篇新的貼文。" : "在 " + platformName + " 上回覆一篇貼文。").Append("\n\n【角色】\n").Append(roleBlock);
        if (own.Count > 0)
        {
            sb.Append("\n【這個角色最近在 ").Append(platformName).Append(" 的貼文】（參考語氣與長短，不要重複內容）\n");
            foreach (var p in own) sb.Append("- ").Append(p.Text.Replace("\n", " ")).Append('\n');
        }
        if (target != null)
        {
            sb.Append("\n【要回覆的貼文】\n").Append(Line(target)).Append('\n');
            if (replies.Count > 0)
            {
                sb.Append("\n【這篇底下已經有的留言】\n");
                foreach (var p in replies) sb.Append(Line(p)).Append('\n');
            }
        }
        else if (!string.IsNullOrWhiteSpace(trend)) sb.Append("\n【最近的趨勢整理】\n").Append(trend.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(topic)) sb.Append("\n【這次的方向】\n").Append(topic.Trim()).Append('\n');
        sb.Append("\n請只寫").Append(target == null ? "貼文" : "回覆").Append("本身：").Append(PostLimit).Append(" 字以內，不要加引號、標題或任何說明。")
          .Append("寫得像這個角色平常會").Append(target == null ? "發" : "留").Append("的樣子；角色不會這樣做的話，寫最接近角色作風的版本。");
        return sb.ToString();
    }

    /// <summary>預演：角色會怎麼發文或回覆（只存起來給你看，不送出）。</summary>
    public async Task<SocialDraft> RehearseAsync(int cid, string platform, int roleId, string? topic, string? replyTo, CancellationToken ct)
    {
        var info = Platform(platform);
        var role = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roleId, ct) ?? throw new StageException(404, "role_not_found", "找不到角色");
        SocialPost? target = null;
        List<SocialPost> replies = [];
        if (Code(replyTo) is { } rc)
        {
            target = await db.SocialPosts.AsNoTracking().FirstOrDefaultAsync(p => p.ClientId == cid && p.Platform == info.Key && p.Code == rc, ct)
                ?? throw new StageException(404, "post_not_found", "找不到這篇貼文");
            var root = target.ThreadCode ?? target.Code;
            replies = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == info.Key && p.ThreadCode == root && p.Code != target.Code && p.Text != "")
                .OrderBy(p => p.PostedAt ?? p.FirstSeenAt).Take(20).ToListAsync(ct);
        }
        var trend = target == null
            ? await db.SocialTrends.AsNoTracking().Where(t => t.ClientId == cid && t.Platform == info.Key).OrderByDescending(t => t.CreatedAt).Select(t => t.Text).FirstOrDefaultAsync(ct)
            : null;
        var own = await OwnPostsAsync(cid, info.Key, role.Id, ct);
        var prompt = RehearsePrompt(info.Name, await RoleBlockAsync(role, info, ct), own, trend, TextUtil.Clip(topic ?? "", 500), target, replies);
        var (text, err, logId) = await AskAsync(PromptPurpose.Rehearse, prompt, "default", role.Id, target == null ? "預演發文" : "預演回覆", ct);
        if (err != null || string.IsNullOrWhiteSpace(text)) throw new StageException(502, "rehearse_failed", "預演失敗：" + (err ?? "沒有回覆"));
        var basis = target != null ? "回覆 @" + target.AuthorHandle + "：" + TextUtil.Clip(target.Text.Replace("\n", " "), 80)
            : (string.IsNullOrWhiteSpace(topic) ? "" : "方向：" + topic.Trim() + "；") + (trend != null ? "參考最近的趨勢整理" : "沒有趨勢整理");
        var d = new SocialDraft
        {
            ClientId = cid, Platform = info.Key, RoleId = role.Id, ReplyToCode = target?.Code, Text = CleanDraft(text), Basis = TextUtil.Clip(basis, 1000),
            Status = SocialDraftStatus.Preview, LogId = logId, CreatedAt = Now,
        };
        db.SocialDrafts.Add(d);
        await db.SaveChangesAsync(ct);
        var old = await db.SocialDrafts.Where(x => x.ClientId == cid && x.Platform == info.Key && x.Status == SocialDraftStatus.Preview)
            .OrderByDescending(x => x.CreatedAt).Skip(50).Select(x => x.Id).ToListAsync(ct);
        if (old.Count > 0) await db.SocialDrafts.Where(x => old.Contains(x.Id)).ExecuteDeleteAsync(ct);
        return d;
    }

    /// <summary>每個帳號最多帶幾篇自己的貼文、每篇底下最多幾則別人的留言。</summary>
    public const int LearnPosts = 200;
    public const int LearnReplies = 10;

    /// <summary>
    /// 從貼文學習：把選的帳號的貼文（以及別人在底下的留言）整理成對話紀錄，交給「匯入對話」分析。
    /// 帳號對應到角色的話，先把帳號加成那個角色的別名，分析出來的人才會對到那個角色。
    /// </summary>
    public async Task<string> LearnTextAsync(int cid, string platform, IReadOnlyCollection<int> accountIds, CancellationToken ct)
    {
        var info = Platform(platform);
        var accounts = await db.SocialAccounts.Where(a => a.ClientId == cid && a.Platform == info.Key && accountIds.Contains(a.Id)).ToListAsync(ct);
        var sb = new StringBuilder();
        foreach (var a in accounts)
        {
            if (a.RoleId is int rid && await db.Roles.FirstOrDefaultAsync(r => r.Id == rid, ct) is { } role
                && role.Name != a.Handle && !role.AliasList().Contains(a.Handle))
            {
                role.Aliases = string.Join("\n", role.AliasList().Append(a.Handle));
                await lib.SaveAsync(role, ct);
            }
            var posts = (await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == info.Key && p.AuthorNorm == a.HandleNorm && p.Text != "")
                .OrderByDescending(p => p.PostedAt ?? p.FirstSeenAt).Take(LearnPosts).ToListAsync(ct)).OrderBy(p => p.PostedAt ?? p.FirstSeenAt).ToList();
            if (posts.Count == 0) continue;
            var codes = posts.Select(p => p.Code).ToList();
            var replies = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == info.Key && p.ThreadCode != null && codes.Contains(p.ThreadCode)
                && p.AuthorNorm != a.HandleNorm && p.Text != "").ToListAsync(ct);
            var parentCodes = posts.Where(x => x.ThreadCode != null).Select(x => x.ThreadCode!).Distinct().ToList();
            var threads = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == info.Key && parentCodes.Contains(p.Code)).ToDictionaryAsync(p => p.Code, ct);
            sb.Append("【").Append(info.Name).Append(" @").Append(a.Handle).Append(" 的貼文").Append(a.DisplayName.Length > 0 ? "（" + a.DisplayName + "）" : "").Append("】\n");
            if (a.Bio.Length > 0) sb.Append("（個人簡介：").Append(a.Bio.Replace("\n", " ")).Append("）\n");
            foreach (var p in posts)
            {
                if (p.ThreadCode is { } tc && threads.TryGetValue(tc, out var parent) && parent.AuthorNorm != a.HandleNorm)
                    sb.Append(parent.AuthorHandle).Append('：').Append(TextUtil.Clip(parent.Text.Replace("\n", " "), 300)).Append('\n');
                sb.Append(a.Handle).Append('：').Append(p.Text.Replace("\n", " ")).Append('\n');
                foreach (var r in replies.Where(r => r.ThreadCode == p.Code).OrderBy(r => r.PostedAt ?? r.FirstSeenAt).Take(LearnReplies))
                    sb.Append(r.AuthorHandle).Append('：').Append(r.Text.Replace("\n", " ")).Append('\n');
            }
            sb.Append('\n');
        }
        return RelayLearn.Clip(sb.ToString());
    }
}
