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

public sealed record SocialPostInput(string? Code, string? Author, string? Text, string? At, string? Thread = null, string? Quote = null, string? Stats = null, int Media = 0, string? Name = null);
public sealed record SocialProfileInput(string? Handle, string? Name = null, string? Bio = null, string? Followers = null, bool IsMe = false);
public sealed record SocialNoticeInput(string? Actor, string? Text, string? Post = null, string? At = null, string? Section = null);

/// <summary>畫面上的帳號名單（粉絲、追蹤中等彈出視窗）裡的一個帳號。</summary>
public sealed record SocialPersonInput(string? Handle, string? Name);

/// <summary>擴充功能讀到的一頁：page 是 feed、post、profile、activity 或 other；People 是開著的帳號名單。</summary>
public sealed record SocialIngestRequest(string? Platform, string? Page, string? Agent, List<SocialPostInput>? Posts, SocialProfileInput? Profile, List<SocialNoticeInput>? Notices,
    List<SocialPersonInput>? People = null);

/// <summary>一次設定很多帳號（例如 Threads 上的追蹤中名單）在 RoleStage 追蹤或不追蹤。</summary>
public sealed record SocialTrackManyRequest(string? Platform, List<string>? Handles, bool Tracked = true);

public sealed record SocialAccountState(string Handle, bool Tracked, bool IsMe, int Posts, string? RoleName);

/// <summary>
/// Posts：這次收到幾篇；NewPosts：其中第一次看到的；Account：個人頁的那個帳號；Tracked：追蹤中的帳號；
/// MediaWanted：要擴充功能把圖片（影片的封面與網址）送來的貼文代號（設定要存、還沒存齊的）。
/// </summary>
public sealed record SocialIngestResult(int Posts, int NewPosts, int Notices, SocialAccountState? Account, List<SocialAccountState> Tracked, string AgentVersion,
    List<string> MediaWanted)
{
    /// <summary>要擴充功能把大頭貼送來的帳號（還沒有，或超過一週沒更新）。</summary>
    public List<string> AvatarWanted { get; init; } = [];
}

/// <summary>帳號的大頭貼（data URL，擴充功能已經縮成小張）。</summary>
public sealed record SocialAvatarRequest(string? Platform, string? Handle, string? Image);

/// <summary>一張圖片或一支影片：Image 是 data URL（影片時是封面，可以沒有）；VideoUrl 是影片的網址。</summary>
public sealed record SocialMediaRequest(string? Platform, string? Code, int Index, string? Kind, string? Image, string? VideoUrl);

public sealed record SocialAccountRequest(string? Platform, string? Handle, bool? Tracked, bool? IsMe);

/// <summary>送出佇列的一篇：Send 是已核准、SendAfter 之後送；Drafts 是等你決定的草稿。</summary>
public sealed record SocialOutboxItem(long Id, string Text, DateTime? SendAfter, string RoleName, string Note, string? Error);
public sealed record SocialOutbox(List<SocialOutboxItem> Send, List<SocialOutboxItem> Drafts)
{
    /// <summary>這把金鑰能不能核准送出。</summary>
    public bool CanApprove { get; init; } = true;
}

/// <summary>
/// 社群平台（Threads 等）：擴充功能把畫面上看到的貼文、個人頁、動態送來，這裡存成帳號與貼文；
/// 使用者在管理頁設定追蹤的帳號、哪個是自己、對應到哪個角色，並做趨勢分析、預演與學習。
/// 只存使用者自己瀏覽時畫面上出現的內容；擴充功能不會自己去開別的頁面。
/// </summary>
public sealed partial class SocialService(RoleStageDb db, AiService ai, RoleLibrary lib, EngineOptions opt, RoleStage.Server.Infrastructure.AppSettingsStore settings, TimeProvider time)
{
    /// <summary>趨勢分析最多帶幾篇、幾個字。</summary>
    public const int TrendPosts = 300;
    public const int TrendChars = 60_000;
    /// <summary>一篇最多幾個字（Threads 500；X 依平台設定）。</summary>
    public const int PostLimit = 500;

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
            var acc = await AccountAsync(cid, platform, author!, accounts, ct);
            acc.LastSeenAt = now;
            if (acc.DisplayName.Length == 0 && !string.IsNullOrWhiteSpace(p.Name)) acc.DisplayName = Clean(p.Name, 100);
        }

        await MatchSentAsync(cid, platform, existing.Values, accounts, ct);

        // 名單上的帳號：記下來（大頭貼與名字），追不追蹤由使用者決定
        foreach (var person in (req.People ?? []).Take(500))
        {
            if (Handle(person.Handle) is not { } ph2) continue;
            var a = await AccountAsync(cid, platform, ph2, accounts, ct);
            a.LastSeenAt = now;
            if (a.DisplayName.Length == 0 && !string.IsNullOrWhiteSpace(person.Name)) a.DisplayName = Clean(person.Name, 100);
        }

        var notices = 0;
        foreach (var n in (req.Notices ?? []).Take(100))
        {
            var actor = Handle(n.Actor) ?? "";
            var text = Clean(n.Text, 1000);
            if (actor.Length == 0 && text.Length == 0) continue;
            if (actor.Length > 0) (await AccountAsync(cid, platform, actor, accounts, ct)).LastSeenAt = now;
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
        var wanted = await MediaWantedAsync(cid, platform, inputs.Where(x => x.P.Media > 0).Select(x => (x.Code!, SocialAccount.Norm(x.Author), x.P.Media)).ToList(), ct);
        var stale = now.AddDays(-AvatarDays);
        var avatars = accounts.Values.Where(a => a.AvatarAt == null || a.AvatarAt < stale).Select(a => a.Handle).Take(30).ToList();
        return new SocialIngestResult(inputs.Count, fresh, notices, shown == null ? null : await StateAsync(shown, ct), await TrackedAsync(cid, platform, ct), RelayService.AgentVersion, wanted)
            { AvatarWanted = avatars };
    }

    /// <summary>大頭貼幾天更新一次。</summary>
    public const int AvatarDays = 7;
    public const int MaxAvatarBytes = 200_000;

    /// <summary>擴充功能送來一個帳號的大頭貼。</summary>
    public async Task SaveAvatarAsync(int cid, SocialAvatarRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform).Key;
        var h = Handle(req.Handle) ?? throw new StageException(400, "bad_handle", "帳號格式不正確");
        var m = System.Text.RegularExpressions.Regex.Match(req.Image ?? "", @"^data:(image/(?:jpeg|png|webp));base64,(.+)$", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (!m.Success) throw new StageException(400, "bad_image", "圖片格式不正確");
        byte[] data;
        try { data = Convert.FromBase64String(m.Groups[2].Value); } catch (FormatException) { throw new StageException(400, "bad_image", "圖片格式不正確"); }
        if (data.Length > MaxAvatarBytes) throw new StageException(413, "image_too_large", "大頭貼太大");
        var a = await AccountAsync(cid, platform, h, [], ct);
        a.AvatarData = data;
        a.AvatarType = m.Groups[1].Value;
        a.AvatarAt = Now;
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- 圖片與影片

    /// <summary>這個平台存哪些帳號的圖片：none、tracked（追蹤的與自己的，預設）、all。</summary>
    public async Task<string> MediaScopeAsync(string platform, CancellationToken ct)
    {
        var v = await settings.GetAsync(RoleStage.Server.Infrastructure.SettingKeys.MediaScope(platform), ct);
        return v is "none" or "all" ? v : "tracked";
    }

    /// <summary>這個帳號的圖片要不要存（平台設定與帳號自己的開關）。</summary>
    public static bool WantsMedia(string scope, SocialAccount? a)
        => scope switch { "all" => a == null || !a.NoMedia, "tracked" => a != null && (a.Tracked || a.IsMe || a.RoleId != null) && !a.NoMedia, _ => false };

    private async Task<List<string>> MediaWantedAsync(int cid, string platform, List<(string Code, string Author, int Count)> posts, CancellationToken ct)
    {
        if (posts.Count == 0) return [];
        var scope = await MediaScopeAsync(platform, ct);
        if (scope == "none") return [];
        var authors = posts.Select(p => p.Author).Distinct().ToList();
        var accounts = await db.SocialAccounts.AsNoTracking().Where(a => a.ClientId == cid && a.Platform == platform && authors.Contains(a.HandleNorm)).ToDictionaryAsync(a => a.HandleNorm, ct);
        var codes = posts.Select(p => p.Code).ToList();
        var have = await db.SocialMedia.AsNoTracking().Where(m => m.ClientId == cid && m.Platform == platform && codes.Contains(m.PostCode))
            .GroupBy(m => m.PostCode).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        return posts.Where(p => WantsMedia(scope, accounts.GetValueOrDefault(p.Author)) && have.GetValueOrDefault(p.Code) < p.Count).Select(p => p.Code).ToList();
    }

    /// <summary>每張圖最大幾位元組（擴充功能已經縮過）。</summary>
    public const int MaxMediaBytes = 3_000_000;

    /// <summary>擴充功能送來一張圖片或一支影片（封面與網址）。設定不存這個帳號的圖片時拒絕。</summary>
    public async Task SaveMediaAsync(int cid, SocialMediaRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform).Key;
        var code = Code(req.Code) ?? throw new StageException(400, "bad_code", "貼文代號格式不正確");
        if (req.Index is < 0 or > 49) throw new StageException(400, "bad_index", "第幾張不正確");
        var post = await db.SocialPosts.AsNoTracking().FirstOrDefaultAsync(p => p.ClientId == cid && p.Platform == platform && p.Code == code, ct)
            ?? throw new StageException(404, "post_not_found", "還沒有存這篇貼文");
        var account = await db.SocialAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.ClientId == cid && a.Platform == platform && a.HandleNorm == post.AuthorNorm, ct);
        if (!WantsMedia(await MediaScopeAsync(platform, ct), account)) throw new StageException(409, "media_off", "設定不存這個帳號的圖片");
        var kind = req.Kind == "video" ? SocialMediaKind.Video : SocialMediaKind.Image;
        byte[]? data = null;
        var type = "image/jpeg";
        if (!string.IsNullOrEmpty(req.Image))
        {
            var m = System.Text.RegularExpressions.Regex.Match(req.Image, @"^data:(image/(?:jpeg|png|webp|gif));base64,(.+)$", System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!m.Success) throw new StageException(400, "bad_image", "圖片格式不正確");
            try { data = Convert.FromBase64String(m.Groups[2].Value); } catch (FormatException) { throw new StageException(400, "bad_image", "圖片格式不正確"); }
            if (data.Length > MaxMediaBytes) throw new StageException(413, "image_too_large", "圖片太大");
            type = m.Groups[1].Value;
        }
        var video = req.VideoUrl?.Trim();
        if (video != null && !(video.StartsWith("https://", StringComparison.Ordinal) || video.StartsWith("http://", StringComparison.Ordinal))) video = null;
        if (data == null && video == null) throw new StageException(400, "empty", "沒有圖片也沒有影片網址");
        var row = await db.SocialMedia.FirstOrDefaultAsync(x => x.ClientId == cid && x.Platform == platform && x.PostCode == code && x.Index == req.Index, ct);
        if (row == null) db.SocialMedia.Add(row = new SocialMedia { ClientId = cid, Platform = platform, PostCode = code, Index = req.Index, CreatedAt = Now });
        row.Kind = kind;
        if (data != null) { row.Data = data; row.MediaType = type; row.Bytes = data.Length; }
        if (video != null) row.VideoUrl = TextUtil.Clip(video, 2000);
        await db.SaveChangesAsync(ct);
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

    /// <summary>一次設定很多帳號追蹤或不追蹤（名單上的帳號）。傳回這次改變的數目。</summary>
    public async Task<int> TrackManyAsync(int cid, SocialTrackManyRequest req, CancellationToken ct)
    {
        var platform = Platform(req.Platform).Key;
        var handles = (req.Handles ?? []).Select(Handle).Where(h => h != null).Select(h => h!).DistinctBy(SocialAccount.Norm).Take(2000).ToList();
        var cache = new Dictionary<string, SocialAccount>();
        var changed = 0;
        foreach (var h in handles)
        {
            var a = await AccountAsync(cid, platform, h, cache, ct);
            if (a.Tracked != req.Tracked) { a.Tracked = req.Tracked; changed++; }
        }
        await db.SaveChangesAsync(ct);
        return changed;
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

    private async Task<(string? Text, string? Error, long LogId)> AskAsync(PromptPurpose purpose, string prompt, string tier, int? roleId, string summary, CancellationToken ct,
        IReadOnlyList<AiImage>? images = null)
    {
        var started = Now;
        AiResult? r = null;
        string? err = null;
        try { r = await ai.CompleteAsync(null, new AiRequest(prompt, tier, Images: images is { Count: > 0 } ? images : null), ct); }
        catch (AiException e) when (images is { Count: > 0 })
        {
            // 來源不接受圖片：不帶圖再送一次（提示裡的圖片說明照留，送出紀錄看得到）
            try { r = await ai.CompleteAsync(null, new AiRequest(prompt, tier), ct); summary += "（來源不接受圖片，改成不帶圖：" + e.Message + "）"; images = null; }
            catch (AiException e2) { err = e2.Message; }
        }
        catch (AiException e) { err = e.Message; }
        if (images is { Count: > 0 }) summary += "（隨附 " + images.Count + " 張圖）";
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

    /// <summary>
    /// 要隨附的圖片：依貼文的順序取有存圖片的，最多到 AI 來源一次能收的張數（來源沒勾「模型看得懂圖片」時不帶）。
    /// 傳回圖片與提示裡的說明（「圖 1：@帳號 的貼文（時間）的第 1 張」）。
    /// </summary>
    private async Task<(List<AiImage> Images, List<string> Notes)> ImagesForAsync(int cid, string platform, IReadOnlyList<SocialPost> posts, CancellationToken ct)
    {
        var limit = AiService.ImageLimit(await ai.ResolveAsync(null, ct));
        if (limit == 0 || posts.Count == 0) return ([], []);
        var codes = posts.Select(p => p.Code).ToList();
        var media = await db.SocialMedia.AsNoTracking().Where(m => m.ClientId == cid && m.Platform == platform && codes.Contains(m.PostCode) && m.Data != null)
            .Select(m => new { m.PostCode, m.Index, m.Kind, m.MediaType, m.Data }).ToListAsync(ct);
        var images = new List<AiImage>();
        var notes = new List<string>();
        foreach (var p in posts)
            foreach (var m in media.Where(x => x.PostCode == p.Code).OrderBy(x => x.Index))
            {
                if (images.Count >= limit) return (images, notes);
                images.Add(new AiImage(m.MediaType, Convert.ToBase64String(m.Data!)));
                notes.Add("圖 " + images.Count + "：@" + p.AuthorHandle + " 的貼文（" + Stamp(p.PostedAt) + "）的第 " + (m.Index + 1) + " 個" + (m.Kind == SocialMediaKind.Video ? "（影片的封面）" : ""));
            }
        return (images, notes);
    }

    private static string ImageSection(IReadOnlyList<string> notes)
        => notes.Count == 0 ? "" : "\n【隨附的圖片】（依順序）\n" + string.Join("\n", notes) + "\n";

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
        // 圖片：依時間，新的貼文優先
        var (images, notes) = await ImagesForAsync(cid, info.Key, posts.Where(p => p.Media > 0).ToList(), ct);
        var (text, err, logId) = await AskAsync(PromptPurpose.Trend, TrendPrompt(info.Name, posts) + ImageSection(notes), "complex", null, "趨勢分析", ct, images);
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
        var aiCodes = AiWritten(cid, platform);
        return await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == platform && handles.Contains(p.AuthorNorm) && p.Text != "" && !aiCodes.Contains(p.Code))
            .OrderByDescending(p => p.PostedAt ?? p.FirstSeenAt).Take(15).ToListAsync(ct);
    }

    /// <summary>AI 替角色寫、送出到平台上的貼文代號：不拿來學，也不當成角色自己的語氣範本（免得把 AI 寫的學成本人）。</summary>
    public IQueryable<string> AiWritten(int cid, string platform)
        => db.SocialDrafts.Where(d => d.ClientId == cid && d.Platform == platform && d.PostedCode != null).Select(d => d.PostedCode!);

    /// <summary>模型的回覆整理成可以貼的內容：去掉前後的引號與說明，不超過平台的字數。</summary>
    public static string CleanDraft(string raw, int limit = PostLimit)
    {
        var t = raw.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal)) t = t.Trim('`').Trim();
        if (t.Length >= 2 && (t[0], t[^1]) is ('「', '」') or ('"', '"') or ('“', '”')) t = t[1..^1].Trim();
        return TextUtil.Clip(t, limit);
    }

    public static string RehearsePrompt(string platformName, string roleBlock, IReadOnlyList<SocialPost> own, string? trend, string? topic, SocialPost? target, IReadOnlyList<SocialPost> replies,
        IReadOnlyList<string>? recent = null, int limit = PostLimit)
    {
        var sb = new StringBuilder();
        sb.Append("你要扮演下面這個角色，").Append(target == null ? "在 " + platformName + " 上自己發一篇新的貼文。" : "在 " + platformName + " 上回覆一篇貼文。").Append("\n\n【角色】\n").Append(roleBlock);
        if (own.Count > 0)
        {
            sb.Append("\n【這個角色最近在 ").Append(platformName).Append(" 的貼文】（參考語氣與長短，不要重複內容）\n");
            foreach (var p in own) sb.Append("- ").Append(p.Text.Replace("\n", " ")).Append('\n');
        }
        if (target == null && recent is { Count: > 0 })
        {
            sb.Append("\n【最近已經替這個角色寫好、排定或剛發出的貼文】（不要重複這些內容與開頭）\n");
            foreach (var t in recent) sb.Append("- ").Append(t.Replace("\n", " ")).Append('\n');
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
        sb.Append("\n請只寫").Append(target == null ? "貼文" : "回覆").Append("本身：").Append(limit).Append(" 字以內，不要加引號、標題或任何說明。")
          .Append("寫得像這個角色平常會").Append(target == null ? "發" : "留").Append("的樣子；角色不會這樣做的話，寫最接近角色作風的版本。");
        return sb.ToString();
    }

    /// <summary>預演：角色會怎麼發文或回覆（只存起來給你看，不送出）。</summary>
    public Task<SocialDraft> RehearseAsync(int cid, string platform, int roleId, string? topic, string? replyTo, CancellationToken ct)
        => WriteAsync(cid, platform, roleId, topic, replyTo, SocialDraftStatus.Preview, "預演", ct);

    /// <summary>角色寫一篇貼文或回覆，存成指定的狀態（預演、草稿或已核准）。</summary>
    public async Task<SocialDraft> WriteAsync(int cid, string platform, int roleId, string? topic, string? replyTo, SocialDraftStatus status, string note, CancellationToken ct)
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
        var since = Now.AddDays(-7);
        var recent = target != null ? new List<string>() : await db.SocialDrafts.AsNoTracking()
            .Where(d => d.ClientId == cid && d.Platform == info.Key && d.RoleId == role.Id && d.ReplyToCode == null && d.CreatedAt >= since
                && (d.Status == SocialDraftStatus.Draft || d.Status == SocialDraftStatus.Approved || d.Status == SocialDraftStatus.Sent))
            .OrderByDescending(d => d.CreatedAt).Take(10).Select(d => d.Text).ToListAsync(ct);
        var prompt = RehearsePrompt(info.Name, await RoleBlockAsync(role, info, ct), own, trend, TextUtil.Clip(topic ?? "", 500), target, replies, recent, info.PostLimit);
        // 回覆時帶上那篇的圖片（看得到圖才回得自然）
        var (images, notes) = target != null && target.Media > 0 ? await ImagesForAsync(cid, info.Key, [target], ct) : ([], []);
        prompt += ImageSection(notes);
        var summary = status == SocialDraftStatus.Preview ? (target == null ? "預演發文" : "預演回覆") : "寫貼文（" + note + "）";
        var (text, err, logId) = await AskAsync(PromptPurpose.Rehearse, prompt, "default", role.Id, summary, ct, images);
        if (err != null || string.IsNullOrWhiteSpace(text)) throw new StageException(502, "rehearse_failed", (status == SocialDraftStatus.Preview ? "預演失敗：" : "寫貼文失敗：") + (err ?? "沒有回覆"));
        var basis = target != null ? "回覆 @" + target.AuthorHandle + "：" + TextUtil.Clip(target.Text.Replace("\n", " "), 80)
            : (string.IsNullOrWhiteSpace(topic) ? "" : "方向：" + topic.Trim() + "；") + (trend != null ? "參考最近的趨勢整理" : "沒有趨勢整理");
        var d = new SocialDraft
        {
            ClientId = cid, Platform = info.Key, RoleId = role.Id, ReplyToCode = target?.Code, Text = CleanDraft(text, info.PostLimit), Basis = TextUtil.Clip(basis, 1000),
            Status = status, Note = note, LogId = logId, CreatedAt = Now, SendAfter = status == SocialDraftStatus.Approved ? Now : null,
        };
        db.SocialDrafts.Add(d);
        await db.SaveChangesAsync(ct);
        // 預演只留最近 50 篇；已送出、不要的留最近 200 篇
        foreach (var (keep, states) in new[] { (50, new[] { SocialDraftStatus.Preview }), (200, new[] { SocialDraftStatus.Sent, SocialDraftStatus.Rejected }) })
        {
            var old = await db.SocialDrafts.Where(x => x.ClientId == cid && x.Platform == info.Key && states.Contains(x.Status))
                .OrderByDescending(x => x.CreatedAt).Skip(keep).Select(x => x.Id).ToListAsync(ct);
            if (old.Count > 0) await db.SocialDrafts.Where(x => old.Contains(x.Id)).ExecuteDeleteAsync(ct);
        }
        return d;
    }

    // ---------------------------------------------------------------- 送出佇列（擴充功能取回、送出、回報）

    /// <summary>核准後超過幾小時擴充功能還沒送，就改回草稿（不要很久以後才發出過時的內容）。</summary>
    public const int StaleSendHours = 2;
    /// <summary>擴充功能開始送之後，幾分鐘沒有回報結果就當成不確定。</summary>
    public const int ClaimMinutes = 3;

    private async Task ExpireAsync(int cid, PlatformInfo info, CancellationToken ct)
    {
        var now = Now;
        var stale = now.AddHours(-StaleSendHours);
        var lost = now.AddMinutes(-ClaimMinutes);
        var list = await db.SocialDrafts.Where(d => d.ClientId == cid && d.Platform == info.Key && d.Status == SocialDraftStatus.Approved
            && ((d.ClaimedAt == null && d.SendAfter < stale) || (d.ClaimedAt != null && d.ClaimedAt < lost))).ToListAsync(ct);
        foreach (var d in list)
        {
            if (d.ClaimedAt != null)
            {
                d.Status = SocialDraftStatus.Failed;
                d.Error = "送出時擴充功能沒有回報結果，請到 " + info.Name + " 確認有沒有發出去（之後讀到你的個人頁時會自動對上）";
            }
            else
            {
                d.Status = SocialDraftStatus.Draft;
                d.SendAfter = null;
                d.Error = "核准後超過 " + StaleSendHours + " 小時擴充功能都沒有送出（沒有連線，或沒有打開 " + info.Name + "），改回草稿";
            }
        }
        if (list.Count > 0) await db.SaveChangesAsync(ct);
    }

    public async Task<SocialOutbox> OutboxAsync(int cid, string? platform, CancellationToken ct)
    {
        var info = Platform(platform);
        await ExpireAsync(cid, info, ct);
        var items = await db.SocialDrafts.AsNoTracking().Where(d => d.ClientId == cid && d.Platform == info.Key && d.ReplyToCode == null
            && (d.Status == SocialDraftStatus.Draft || (d.Status == SocialDraftStatus.Approved && d.ClaimedAt == null))).OrderBy(d => d.CreatedAt).ToListAsync(ct);
        var ids = items.Select(d => d.RoleId).Distinct().ToList();
        var names = await db.Roles.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        SocialOutboxItem Item(SocialDraft d) => new(d.Id, d.Text, d.SendAfter, names.GetValueOrDefault(d.RoleId, ""), d.Note, d.Error);
        return new SocialOutbox(
            items.Where(d => d.Status == SocialDraftStatus.Approved).OrderBy(d => d.SendAfter).Select(Item).ToList(),
            items.Where(d => d.Status == SocialDraftStatus.Draft).Select(Item).ToList());
    }

    private async Task<SocialDraft> DraftOfAsync(int cid, long id, CancellationToken ct)
        => await db.SocialDrafts.FirstOrDefaultAsync(d => d.Id == id && d.ClientId == cid, ct) ?? throw new StageException(404, "draft_not_found", "找不到這篇");

    /// <summary>擴充功能要開始送這篇：只有一個分頁拿得到（同時兩個分頁開著也不會發兩次）。</summary>
    public async Task ClaimAsync(int cid, long id, CancellationToken ct)
    {
        var now = Now;
        var n = await db.SocialDrafts.Where(d => d.Id == id && d.ClientId == cid && d.Status == SocialDraftStatus.Approved && d.ClaimedAt == null && d.SendAfter <= now)
            .ExecuteUpdateAsync(x => x.SetProperty(d => d.ClaimedAt, now), ct);
        if (n == 0) throw new StageException(409, "not_sendable", "這篇已經在送、已經送出、被取消，或還沒到時間");
    }

    /// <summary>送出的結果。</summary>
    public async Task AckAsync(int cid, long id, bool ok, string? error, CancellationToken ct)
    {
        var d = await DraftOfAsync(cid, id, ct);
        if (d.Status is not (SocialDraftStatus.Approved or SocialDraftStatus.Failed)) return;
        if (ok) { d.Status = SocialDraftStatus.Sent; d.SentAt = Now; d.Error = null; }
        else { d.Status = SocialDraftStatus.Failed; d.Error = TextUtil.Clip(string.IsNullOrWhiteSpace(error) ? "送出失敗" : error.Trim(), 500); }
        d.ClaimedAt = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>倒數中取消（改回草稿）。</summary>
    public async Task HoldAsync(int cid, long id, CancellationToken ct)
    {
        var d = await DraftOfAsync(cid, id, ct);
        if (d.Status != SocialDraftStatus.Approved || d.ClaimedAt != null) throw new StageException(409, "not_holdable", "這篇已經在送或已經送出");
        d.Status = SocialDraftStatus.Draft;
        d.SendAfter = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>核准（可以帶改過的內容）：馬上可以送。預演的發文、草稿、失敗的都可以核准。</summary>
    public async Task ApproveAsync(int cid, long id, string? text, CancellationToken ct)
    {
        var d = await DraftOfAsync(cid, id, ct);
        if (d.ReplyToCode != null) throw new StageException(400, "reply_not_supported", "回覆留言之後的版本才會送出；目前只能預演");
        if (d.Status is not (SocialDraftStatus.Draft or SocialDraftStatus.Failed or SocialDraftStatus.Preview or SocialDraftStatus.Rejected))
            throw new StageException(409, "not_approvable", "這篇已經排定或已經送出");
        if (!string.IsNullOrWhiteSpace(text)) d.Text = CleanDraft(text, PlatformCatalog.Get(d.Platform)?.PostLimit ?? PostLimit);
        if (d.Text.Length == 0) throw new StageException(400, "empty", "內容是空的");
        d.Status = SocialDraftStatus.Approved;
        d.SendAfter = Now;
        d.ClaimedAt = null;
        d.Error = null;
        await db.SaveChangesAsync(ct);
    }

    public async Task RejectAsync(int cid, long id, CancellationToken ct)
    {
        var d = await DraftOfAsync(cid, id, ct);
        if (d.Status == SocialDraftStatus.Sent || (d.Status == SocialDraftStatus.Approved && d.ClaimedAt != null)) throw new StageException(409, "not_rejectable", "這篇已經在送或已經送出");
        d.Status = SocialDraftStatus.Rejected;
        d.SendAfter = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>改內容（草稿、失敗的、預演）。</summary>
    public async Task EditAsync(int cid, long id, string text, CancellationToken ct)
    {
        var d = await DraftOfAsync(cid, id, ct);
        if (d.Status is SocialDraftStatus.Sent or SocialDraftStatus.Approved) throw new StageException(409, "not_editable", "已經排定或送出的不能改；先取消再改");
        if (!string.IsNullOrWhiteSpace(text)) d.Text = CleanDraft(text, PlatformCatalog.Get(d.Platform)?.PostLimit ?? PostLimit);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>預演的發文改成草稿（放進發文的草稿裡等你核准）。</summary>
    public async Task ToDraftAsync(int cid, long id, CancellationToken ct)
    {
        var d = await DraftOfAsync(cid, id, ct);
        if (d.ReplyToCode != null) throw new StageException(400, "reply_not_supported", "回覆留言之後的版本才會送出；目前只能預演");
        if (d.Status != SocialDraftStatus.Preview) return;
        d.Status = SocialDraftStatus.Draft;
        d.Note = "預演改成草稿";
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 讀到自己的貼文時，和送出的草稿對上（記下平台上的代號）。送出時沒回報結果、標成失敗的，對上了就改成已送出。
    /// 對上的貼文是 AI 寫的：之後不拿來學，也不當成角色自己的語氣範本。
    /// </summary>
    private async Task MatchSentAsync(int cid, string platform, IEnumerable<SocialPost> posts, Dictionary<string, SocialAccount> accounts, CancellationToken ct)
    {
        var me = accounts.Values.FirstOrDefault(a => a.IsMe)
            ?? await db.SocialAccounts.FirstOrDefaultAsync(a => a.ClientId == cid && a.Platform == platform && a.IsMe, ct);
        if (me == null) return;
        var mine = posts.Where(p => p.AuthorNorm == me.HandleNorm && p.ThreadCode == null && p.Text.Length > 0).ToList();
        if (mine.Count == 0) return;
        var since = Now.AddDays(-14);
        var used = await AiWritten(cid, platform).ToListAsync(ct);
        var sent = await db.SocialDrafts.Where(d => d.ClientId == cid && d.Platform == platform && d.PostedCode == null && d.CreatedAt >= since
            && (d.Status == SocialDraftStatus.Sent || d.Status == SocialDraftStatus.Failed)).ToListAsync(ct);
        static string N(string t) => new string(t.Where(c => !char.IsWhiteSpace(c)).ToArray()).TrimEnd('…');
        foreach (var d in sent)
        {
            var dt = N(d.Text);
            var hit = mine.FirstOrDefault(p => !used.Contains(p.Code) && N(p.Text) is var pt && pt.Length > 0
                && (pt == dt || (Math.Min(pt.Length, dt.Length) >= 10 && (pt.StartsWith(dt, StringComparison.Ordinal) || dt.StartsWith(pt, StringComparison.Ordinal)))));
            if (hit == null) continue;
            used.Add(hit.Code);
            d.PostedCode = hit.Code;
            if (d.Status == SocialDraftStatus.Failed) { d.Status = SocialDraftStatus.Sent; d.Error = null; d.SentAt ??= hit.PostedAt ?? Now; }
        }
    }

    // ---------------------------------------------------------------- 排程發文

    public async Task<SocialSchedule> ScheduleAsync(int cid, string platform, CancellationToken ct)
    {
        var info = Platform(platform);
        var s = await db.SocialSchedules.FirstOrDefaultAsync(x => x.ClientId == cid && x.Platform == info.Key, ct);
        if (s != null) return s;
        s = new SocialSchedule { ClientId = cid, Platform = info.Key };
        db.SocialSchedules.Add(s);
        await db.SaveChangesAsync(ct);
        return s;
    }

    /// <summary>排程用哪個角色：排程選的，否則你的帳號對應的角色，再不然是 Team+ 代答的分身。</summary>
    public async Task<int?> ScheduleRoleAsync(SocialSchedule s, CancellationToken ct)
    {
        if (s.RoleId is int rid && await db.Roles.AnyAsync(r => r.Id == rid, ct)) return rid;
        var mine = await db.SocialAccounts.Where(a => a.ClientId == s.ClientId && a.Platform == s.Platform && a.IsMe).Select(a => a.RoleId).FirstOrDefaultAsync(ct);
        if (mine != null) return mine;
        return await db.RelayProfiles.Where(p => p.ClientId == s.ClientId).Select(p => p.RoleId).FirstOrDefaultAsync(ct);
    }

    /// <summary>排程最多累積幾篇沒處理的草稿（你不核准就先不寫新的）。</summary>
    public const int MaxWaitingDrafts = 3;

    /// <summary>
    /// 跑一次排程：時段外、24 小時內已經寫到上限、草稿堆著沒處理時不寫，晚一點再看。manual＝「現在寫一篇」：不看時段與上限，一律寫成草稿。
    /// 傳回寫好的那篇，或沒寫的原因。
    /// </summary>
    public async Task<(SocialDraft? Draft, string? Skipped)> RunScheduleAsync(SocialSchedule s, bool manual, CancellationToken ct)
    {
        var info = Platform(s.Platform);
        var now = Now;
        var interval = Math.Clamp(s.IntervalMinutes, 30, 7 * 24 * 60);
        string? skipped = null;
        if (!manual)
        {
            if (!ReplyHours.IsOpen(s.Hours, now, ReplyHours.Zone(opt.TimeZone))) { s.NextAt = now.AddMinutes(15); skipped = "不在發文時段"; }
            else if (await db.SocialDrafts.CountAsync(d => d.ClientId == s.ClientId && d.Platform == info.Key && d.Note == "排程" && d.CreatedAt > now.AddHours(-24), ct) >= Math.Max(1, s.DailyCap))
            { s.NextAt = now.AddMinutes(30); skipped = "24 小時內已經寫了 " + s.DailyCap + " 篇"; }
            else if (!s.AutoSend && await db.SocialDrafts.CountAsync(d => d.ClientId == s.ClientId && d.Platform == info.Key && d.Note == "排程" && d.Status == SocialDraftStatus.Draft, ct) >= MaxWaitingDrafts)
            { s.NextAt = now.AddMinutes(interval); skipped = "還有 " + MaxWaitingDrafts + " 篇排程的草稿等你決定，先不寫新的"; }
            if (skipped != null) { await db.SaveChangesAsync(ct); return (null, skipped); }
        }
        SocialDraft? d = null;
        var roleId = await ScheduleRoleAsync(s, ct);
        if (roleId == null) s.LastError = "還沒選用哪個角色寫（排程設定、你的帳號對應的角色、或 Team+ 的分身都沒有）";
        else
        {
            try
            {
                if (s.RefreshTrend)
                {
                    var last = await db.SocialTrends.Where(t => t.ClientId == s.ClientId && t.Platform == info.Key).MaxAsync(t => (DateTime?)t.CreatedAt, ct);
                    if (last == null || last < now.AddDays(-1))
                    {
                        try { await AnalyzeTrendAsync(s.ClientId, info.Key, 7, ct); }
                        catch (StageException e) when (e.Code == "no_posts") { /* 沒有貼文可以分析：不用趨勢 */ }
                    }
                }
                var topics = s.Topics.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                string? topic = null;
                if (topics.Length > 0) { topic = topics[s.TopicIndex % topics.Length]; s.TopicIndex = (s.TopicIndex + 1) % topics.Length; }
                var auto = s.AutoSend && !manual;
                d = await WriteAsync(s.ClientId, info.Key, roleId.Value, topic, null, auto ? SocialDraftStatus.Approved : SocialDraftStatus.Draft, manual ? "手動" : "排程", ct);
                if (auto) d.SendAfter = now.AddMinutes(Math.Clamp(s.AutoDelayMinutes, 0, 24 * 60));
                s.LastError = null;
            }
            catch (StageException e) { s.LastError = TextUtil.Clip(e.Message, 500); }
        }
        s.LastRunAt = now;
        if (!manual) s.NextAt = now.AddMinutes(interval);
        await db.SaveChangesAsync(ct);
        return (d, d == null ? s.LastError : null);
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
            var aiCodes = AiWritten(cid, info.Key);
            var posts = (await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == info.Key && p.AuthorNorm == a.HandleNorm && p.Text != "" && !aiCodes.Contains(p.Code))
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
                sb.Append(a.Handle).Append('：').Append(p.Text.Replace("\n", " ")).Append(p.Media > 0 ? "（附 " + p.Media + " 張圖或影片）" : "").Append('\n');
                foreach (var r in replies.Where(r => r.ThreadCode == p.Code).OrderBy(r => r.PostedAt ?? r.FirstSeenAt).Take(LearnReplies))
                    sb.Append(r.AuthorHandle).Append('：').Append(r.Text.Replace("\n", " ")).Append('\n');
            }
            sb.Append('\n');
        }
        return RelayLearn.Clip(sb.ToString());
    }
}

/// <summary>
/// 排程發文：每隔 Engine:SocialScheduleSeconds 秒（預設 60，0 表示不做）看看哪些排程到時間了，各寫一篇。失敗記在排程上，下次再試。
/// </summary>
public sealed class SocialScheduleWorker(IServiceScopeFactory scopes, EngineOptions opt, TimeProvider time, ILogger<SocialScheduleWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (opt.SocialScheduleSeconds <= 0) return;
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(opt.SocialScheduleSeconds), time, stop); }
            catch (OperationCanceledException) { break; }
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
                var social = scope.ServiceProvider.GetRequiredService<SocialService>();
                var now = time.GetUtcNow().UtcDateTime;
                foreach (var s in await db.SocialSchedules.Where(x => x.Enabled && (x.NextAt == null || x.NextAt <= now)).ToListAsync(stop))
                {
                    var (d, skipped) = await social.RunScheduleAsync(s, false, stop);
                    if (d != null) log.LogInformation("排程寫好一篇 {Id}（{Status}）", d.Id, d.Status);
                    else log.LogInformation("排程沒有寫：{Why}", skipped);
                }
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning(e, "排程發文失敗"); }
        }
    }
}
