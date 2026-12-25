using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Platforms;
using RoleStage.Server.Social;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Platforms;

/// <summary>
/// 社群平台（目前是 Threads）的管理頁：擴充功能讀到的貼文、帳號（追蹤、自己、對應的角色、標籤）、動態，
/// 趨勢分析與預演（角色會怎麼發文或回覆，只看不送），以及從貼文學習（轉到「匯入對話」確認）。
/// </summary>
public class SocialModel(RoleStageDb db, SocialService social, PendingImports pending, TimeProvider time) : PageModel
{
    public sealed record AccountRow(SocialAccount A, int Posts, DateTime? LastPost, string? RoleName);

    public PlatformInfo Info = null!;
    public List<ApiClient> Clients = [];
    public ApiClient? Client;
    public DateTime? LastSeen;
    public string? Agent;
    public List<AccountRow> Accounts = [];
    public List<SocialPost> Posts = [];
    public List<SocialNotice> Notices = [];
    public List<SocialTrend> Trends = [];
    public List<SocialDraft> Drafts = [];
    public List<(int Id, string Name)> Roles = [];
    /// <summary>預演預設用的角色：自己的帳號對應的角色，否則代答的分身。</summary>
    public int? DefaultRoleId;
    public Dictionary<string, SocialPost> PostByCode = [];
    /// <summary>貼文的圖片與影片（不含圖片本身）：貼文代號 → 依順序。</summary>
    public Dictionary<string, List<(long Id, SocialMediaKind Kind, bool HasImage, string? VideoUrl)>> MediaByCode = [];
    public string MediaScope = "tracked";
    /// <summary>帳號（小寫）→ 帳號（顯示大頭貼與名字用）。</summary>
    public Dictionary<string, SocialAccount> AccountByNorm = [];
    public SocialAccount? AccountOf(string handle) => AccountByNorm.GetValueOrDefault(SocialAccount.Norm(handle));
    public DateTime Now => time.GetUtcNow().UtcDateTime;

    [BindProperty(SupportsGet = true)] public string Key { get; set; } = "";
    [BindProperty(SupportsGet = true)] public int? ClientId { get; set; }
    /// <summary>分頁：posts（預設）、accounts、notices、trend、learn。</summary>
    [BindProperty(SupportsGet = true, Name = "tab")] public string? TabArg { get; set; }
    public string Tab => TabArg is "accounts" or "notices" or "trend" or "learn" or "compose" ? TabArg : "posts";
    public SocialSchedule? Schedule;
    /// <summary>排程實際會用的角色。</summary>
    public int? ScheduleRoleId;
    /// <summary>發文分頁：等你決定的、排定送出的、最近送出或失敗的。</summary>
    public List<SocialDraft> Waiting = [], Queued = [], History = [];
    /// <summary>等你決定的草稿與失敗的（分頁上的數字）。</summary>
    public int WaitingCount;
    /// <summary>貼文分頁顯示誰的：tracked（追蹤的與自己的，預設）、all。</summary>
    [BindProperty(SupportsGet = true)] public string? Who { get; set; }
    /// <summary>預演回覆的貼文代號（從貼文分頁按「預演回覆」帶過來）。</summary>
    [BindProperty(SupportsGet = true)] public string? ReplyTo { get; set; }

    public List<string> AllTags => Accounts.SelectMany(a => TagText.List(a.A.Tags)).DistinctBy(t => t.ToLowerInvariant()).Order(StringComparer.Ordinal).ToList();

    /// <summary>平台上的網址（點了在新分頁打開）。</summary>
    public string WebUrl(string path) => (Info.Key == "threads" ? "https://www.threads.com" : "") + path;

    private string Here(string? tab = null) => "/platforms/" + Info.Key + "?clientId=" + ClientId + (tab != null ? "&tab=" + tab : "");

    private bool Resolve()
    {
        if (PlatformCatalog.Get(Key) is not { Kind: PlatformKind.Social, Available: true } p) return false;
        Info = p;
        return true;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!Resolve()) return NotFound();
        await LoadAsync();
        return Page();
    }

    private async Task LoadAsync()
    {
        var key = Info.Key;
        var ids = await db.SocialAccounts.AsNoTracking().Where(a => a.Platform == key).Select(a => a.ClientId).Distinct().ToListAsync();
        Clients = await db.ApiClients.AsNoTracking().Where(c => ids.Contains(c.Id)).OrderBy(c => c.Name).ToListAsync();
        Client = Clients.FirstOrDefault(c => c.Id == ClientId) ?? Clients.FirstOrDefault();
        Roles = (await db.Roles.AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Id, r.Name }).ToListAsync()).Select(r => (r.Id, r.Name)).ToList();
        if (Client == null) return;
        var cid = Client.Id;
        ClientId = cid;
        var seen = await db.AppSettings.AsNoTracking().Where(s => s.Key == SocialService.SeenKey(cid, key)).Select(s => s.Value).FirstOrDefaultAsync();
        if (seen?.Split('|', 2) is [var at, var agent])
        {
            LastSeen = DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            Agent = agent;
        }
        // 不載入大頭貼本身（帳號多時很大），只要有沒有
        var accounts = await db.SocialAccounts.AsNoTracking().Where(a => a.ClientId == cid && a.Platform == key).Select(a => new SocialAccount
        {
            Id = a.Id, ClientId = a.ClientId, Platform = a.Platform, Handle = a.Handle, HandleNorm = a.HandleNorm, DisplayName = a.DisplayName, Bio = a.Bio,
            Followers = a.Followers, Tracked = a.Tracked, IsMe = a.IsMe, NoMedia = a.NoMedia, RoleId = a.RoleId, Tags = a.Tags,
            FirstSeenAt = a.FirstSeenAt, LastSeenAt = a.LastSeenAt, ProfileAt = a.ProfileAt, AvatarAt = a.AvatarAt,
        }).ToListAsync();
        AccountByNorm = accounts.ToDictionary(a => a.HandleNorm);
        var counts = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == key)
            .GroupBy(p => p.AuthorNorm).Select(g => new { g.Key, N = g.Count(), Last = g.Max(p => p.PostedAt ?? p.FirstSeenAt) }).ToDictionaryAsync(x => x.Key);
        var roleNames = Roles.ToDictionary(r => r.Id, r => r.Name);
        Accounts = accounts.Select(a => new AccountRow(a, counts.TryGetValue(a.HandleNorm, out var c) ? c.N : 0, counts.TryGetValue(a.HandleNorm, out var c2) ? c2.Last : null,
                a.RoleId is int rid ? roleNames.GetValueOrDefault(rid) : null))
            .OrderByDescending(a => a.A.IsMe).ThenByDescending(a => a.A.Tracked).ThenByDescending(a => a.Posts).ToList();
        var mine = accounts.FirstOrDefault(a => a.IsMe);
        DefaultRoleId = mine?.RoleId ?? await db.RelayProfiles.AsNoTracking().Where(p => p.ClientId == cid).Select(p => p.RoleId).FirstOrDefaultAsync();

        if (Tab == "posts")
        {
            var q = db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == key);
            if (Who != "all")
            {
                var follow = accounts.Where(a => a.Tracked || a.IsMe).Select(a => a.HandleNorm).ToList();
                q = q.Where(p => follow.Contains(p.AuthorNorm));
            }
            Posts = await q.OrderByDescending(p => p.PostedAt ?? p.FirstSeenAt).Take(500).ToListAsync();
            var codes = Posts.Where(p => p.Media > 0).Select(p => p.Code).ToList();
            MediaByCode = (await db.SocialMedia.AsNoTracking().Where(m => m.ClientId == cid && m.Platform == key && codes.Contains(m.PostCode))
                    .OrderBy(m => m.Index).Select(m => new { m.Id, m.PostCode, m.Kind, HasImage = m.Data != null, m.VideoUrl }).ToListAsync())
                .GroupBy(m => m.PostCode).ToDictionary(g => g.Key, g => g.Select(m => (m.Id, m.Kind, m.HasImage, m.VideoUrl)).ToList());
            var threadCodes = Posts.Where(p => p.ThreadCode != null).Select(p => p.ThreadCode!).Distinct().ToList();
            PostByCode = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == key && threadCodes.Contains(p.Code)).ToDictionaryAsync(p => p.Code);
        }
        MediaScope = await social.MediaScopeAsync(key, HttpContext.RequestAborted);
        WaitingCount = await db.SocialDrafts.CountAsync(d => d.ClientId == cid && d.Platform == key && d.ReplyToCode == null && (d.Status == SocialDraftStatus.Draft || d.Status == SocialDraftStatus.Failed));
        if (Tab == "compose") await LoadComposeAsync(cid);
        if (Tab == "notices")
            Notices = await db.SocialNotices.AsNoTracking().Where(n => n.ClientId == cid && n.Platform == key).OrderByDescending(n => n.At ?? n.SeenAt).Take(300).ToListAsync();
        if (Tab == "trend")
        {
            Trends = await db.SocialTrends.AsNoTracking().Where(t => t.ClientId == cid && t.Platform == key).OrderByDescending(t => t.CreatedAt).Take(20).ToListAsync();
            Drafts = await db.SocialDrafts.AsNoTracking().Where(d => d.ClientId == cid && d.Platform == key && d.Status == SocialDraftStatus.Preview).OrderByDescending(d => d.CreatedAt).Take(30).ToListAsync();
            var codes = Drafts.Where(d => d.ReplyToCode != null).Select(d => d.ReplyToCode!).Append(SocialService.Code(ReplyTo) ?? "").Distinct().ToList();
            PostByCode = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == key && codes.Contains(p.Code)).ToDictionaryAsync(p => p.Code);
        }
    }

    private async Task LoadComposeAsync(int cid)
    {
        Schedule = await social.ScheduleAsync(cid, Info.Key, HttpContext.RequestAborted);
        ScheduleRoleId = await social.ScheduleRoleAsync(Schedule, HttpContext.RequestAborted);
        await social.OutboxAsync(cid, Info.Key, HttpContext.RequestAborted); // 順便把太久沒送的改回草稿
        var list = await db.SocialDrafts.AsNoTracking().Where(d => d.ClientId == cid && d.Platform == Info.Key && d.ReplyToCode == null && d.Status != SocialDraftStatus.Preview)
            .OrderByDescending(d => d.CreatedAt).Take(200).ToListAsync();
        Waiting = list.Where(d => d.Status == SocialDraftStatus.Draft).OrderBy(d => d.CreatedAt).ToList();
        Queued = list.Where(d => d.Status == SocialDraftStatus.Approved).OrderBy(d => d.SendAfter).ToList();
        History = list.Where(d => d.Status is SocialDraftStatus.Sent or SocialDraftStatus.Failed or SocialDraftStatus.Rejected).Take(50).ToList();
    }

    public string RoleName(int id) => Roles.FirstOrDefault(r => r.Id == id).Name ?? "（已刪除的角色）";

    /// <summary>一個帳號的設定：追蹤、自己的帳號、對應的角色、標籤。</summary>
    /// <summary>帳號的大頭貼。</summary>
    public async Task<IActionResult> OnGetAvatarAsync(int id)
    {
        if (!Resolve()) return NotFound();
        var a = await db.SocialAccounts.AsNoTracking().Where(x => x.Id == id && x.Platform == Info.Key).Select(x => new { x.AvatarData, x.AvatarType }).FirstOrDefaultAsync();
        if (a?.AvatarData == null) return NotFound();
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(a.AvatarData, a.AvatarType ?? "image/jpeg");
    }

    /// <summary>貼文的圖片（影片時是封面）。</summary>
    public async Task<IActionResult> OnGetMediaAsync(long id)
    {
        if (!Resolve()) return NotFound();
        var m = await db.SocialMedia.AsNoTracking().Where(x => x.Id == id && x.Platform == Info.Key).Select(x => new { x.Data, x.MediaType }).FirstOrDefaultAsync();
        return m?.Data == null ? NotFound() : File(m.Data, m.MediaType);
    }

    public async Task<IActionResult> OnPostAccountAsync(int clientId, int id, bool tracked, bool isMe, int? roleId, string? tagText, bool media)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        var a = await db.SocialAccounts.FirstOrDefaultAsync(x => x.Id == id && x.ClientId == clientId && x.Platform == Info.Key);
        if (a == null) return Redirect(Here("accounts"));
        a.Tracked = tracked;
        a.NoMedia = !media;
        if (isMe && !a.IsMe)
            foreach (var o in await db.SocialAccounts.Where(x => x.ClientId == clientId && x.Platform == Info.Key && x.IsMe).ToListAsync()) o.IsMe = false;
        a.IsMe = isMe;
        a.RoleId = roleId is int rid && await db.Roles.AnyAsync(r => r.Id == rid) ? rid : null;
        a.Tags = TagText.Normalize((tagText ?? "").Split(new[] { ',', '，', '、', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        await db.SaveChangesAsync();
        TempData["Flash"] = "已儲存 @" + a.Handle;
        return Redirect(Here("accounts"));
    }

    /// <summary>勾選的帳號一次追蹤、取消追蹤、加或移除標籤。</summary>
    public async Task<IActionResult> OnPostAccountsAsync(int clientId, int[] ids, string act, string? tag)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        var list = await db.SocialAccounts.Where(x => x.ClientId == clientId && x.Platform == Info.Key && ids.Contains(x.Id)).ToListAsync();
        if (list.Count == 0) { TempData["FlashErr"] = "請先勾選帳號"; return Redirect(Here("accounts")); }
        tag = (tag ?? "").Trim();
        switch (act)
        {
            case "track": list.ForEach(a => a.Tracked = true); TempData["Flash"] = "追蹤 " + list.Count + " 個帳號"; break;
            case "untrack": list.ForEach(a => a.Tracked = false); TempData["Flash"] = "取消追蹤 " + list.Count + " 個帳號"; break;
            case "addtag" when tag.Length > 0: list.ForEach(a => a.Tags = TagText.Add(a.Tags, tag)); TempData["Flash"] = list.Count + " 個帳號加上標籤「" + tag + "」"; break;
            case "removetag" when tag.Length > 0: list.ForEach(a => a.Tags = TagText.Remove(a.Tags, tag)); TempData["Flash"] = list.Count + " 個帳號移除標籤「" + tag + "」"; break;
            default: TempData["FlashErr"] = "請輸入標籤"; return Redirect(Here("accounts"));
        }
        await db.SaveChangesAsync();
        return Redirect(Here("accounts"));
    }

    public async Task<IActionResult> OnPostTrendAsync(int clientId, int days)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        try { var t = await social.AnalyzeTrendAsync(clientId, Info.Key, days, HttpContext.RequestAborted); TempData["Flash"] = "趨勢分析好了（" + t.Scope + "）"; }
        catch (StageException e) { TempData["FlashErr"] = e.Message; }
        return Redirect(Here("trend"));
    }

    public async Task<IActionResult> OnPostRehearseAsync(int clientId, int roleId, string? topic, string? replyTo)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        try
        {
            var d = await social.RehearseAsync(clientId, Info.Key, roleId, topic, string.IsNullOrWhiteSpace(replyTo) ? null : replyTo, HttpContext.RequestAborted);
            TempData["Flash"] = d.ReplyToCode == null ? "預演好了：下面是角色會發的貼文（不會送出）" : "預演好了：下面是角色會留的回覆（不會送出）";
        }
        catch (StageException e) { TempData["FlashErr"] = e.Message; }
        return Redirect(Here("trend"));
    }

    public async Task<IActionResult> OnPostDeleteDraftAsync(int clientId, long id)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        await db.SocialDrafts.Where(d => d.Id == id && d.ClientId == clientId && d.Platform == Info.Key).ExecuteDeleteAsync();
        return Redirect(Here("trend"));
    }

    /// <summary>排程設定。開啟時（原本關著）馬上開始算：第一篇在下一次檢查時寫。</summary>
    public async Task<IActionResult> OnPostScheduleAsync(int clientId, bool enabled, int? roleId, int intervalHours, string? hours, string? topics, bool autoSend, int autoDelayMinutes, int dailyCap, bool refreshTrend)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        var err = (string?)null;
        RoleStage.Server.Engine.ReplyHours.Parse(hours, out err);
        if (err != null) { TempData["FlashErr"] = "發文時段：" + err; return Redirect(Here("compose")); }
        var s = await social.ScheduleAsync(clientId, Info.Key, HttpContext.RequestAborted);
        if (enabled && !s.Enabled) s.NextAt = time.GetUtcNow().UtcDateTime;
        s.Enabled = enabled;
        s.RoleId = roleId is int rid && await db.Roles.AnyAsync(r => r.Id == rid) ? rid : null;
        s.IntervalMinutes = Math.Clamp(intervalHours, 1, 168) * 60;
        s.Hours = (hours ?? "").Trim();
        s.Topics = string.Join("\n", (topics ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (s.Topics.Length > 2000) s.Topics = s.Topics[..2000];
        s.AutoSend = autoSend;
        s.AutoDelayMinutes = Math.Clamp(autoDelayMinutes, 0, 1440);
        s.DailyCap = Math.Clamp(dailyCap, 1, 50);
        s.RefreshTrend = refreshTrend;
        await db.SaveChangesAsync();
        TempData["Flash"] = enabled ? "已儲存排程：每 " + intervalHours + " 小時寫一篇" + (autoSend ? "，自動送出" : "，寫成草稿等你核准") : "已儲存（排程關閉中）";
        return Redirect(Here("compose"));
    }

    /// <summary>現在寫一篇（不看時段與上限，一律寫成草稿）。</summary>
    public async Task<IActionResult> OnPostWriteNowAsync(int clientId)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        var s = await social.ScheduleAsync(clientId, Info.Key, HttpContext.RequestAborted);
        var (d, why) = await social.RunScheduleAsync(s, true, HttpContext.RequestAborted);
        if (d != null) TempData["Flash"] = "寫好一篇草稿，請在下面確認";
        else TempData["FlashErr"] = why ?? "沒有寫出來";
        return Redirect(Here("compose"));
    }

    /// <summary>草稿與排定的貼文：approve（核准送出，可以帶改過的內容）、save（只存內容）、reject、hold（取消排定）、todraft（預演改成草稿）。</summary>
    public async Task<IActionResult> OnPostPostAsync(int clientId, long id, string act, string? text)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        var ct = HttpContext.RequestAborted;
        try
        {
            switch (act)
            {
                case "approve": await social.ApproveAsync(clientId, id, text, ct); TempData["Flash"] = "已核准：擴充功能會在 " + Info.Name + " 打開時送出"; break;
                case "save": await social.EditAsync(clientId, id, text ?? "", ct); TempData["Flash"] = "已存內容"; break;
                case "reject": await social.RejectAsync(clientId, id, ct); TempData["Flash"] = "已略過這篇"; break;
                case "hold": await social.HoldAsync(clientId, id, ct); TempData["Flash"] = "已取消，改回草稿"; break;
                case "todraft": await social.ToDraftAsync(clientId, id, ct); TempData["Flash"] = "已放進發文的草稿"; return Redirect(Here("compose"));
            }
        }
        catch (StageException e) { TempData["FlashErr"] = e.Message; }
        return Redirect(Here(act == "todraft" ? "trend" : "compose"));
    }

    /// <summary>選的帳號的貼文整理成對話紀錄，轉到「匯入對話」分析並逐一確認。</summary>
    public async Task<IActionResult> OnPostLearnAsync(int clientId, int[] ids)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        var text = await social.LearnTextAsync(clientId, Info.Key, ids, HttpContext.RequestAborted);
        if (text.Trim().Length < 20) { TempData["FlashErr"] = "選的帳號還沒有存下貼文（或太少），請先在 " + Info.Name + " 瀏覽他們的個人頁"; return Redirect(Here("learn")); }
        return Redirect("/roles/convert?pending=" + pending.Put(text));
    }
}
