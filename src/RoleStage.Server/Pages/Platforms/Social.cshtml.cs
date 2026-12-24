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
    public DateTime Now => time.GetUtcNow().UtcDateTime;

    [BindProperty(SupportsGet = true)] public string Key { get; set; } = "";
    [BindProperty(SupportsGet = true)] public int? ClientId { get; set; }
    /// <summary>分頁：posts（預設）、accounts、notices、trend、learn。</summary>
    [BindProperty(SupportsGet = true, Name = "tab")] public string? TabArg { get; set; }
    public string Tab => TabArg is "accounts" or "notices" or "trend" or "learn" ? TabArg : "posts";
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
        var accounts = await db.SocialAccounts.AsNoTracking().Where(a => a.ClientId == cid && a.Platform == key).ToListAsync();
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
            var threadCodes = Posts.Where(p => p.ThreadCode != null).Select(p => p.ThreadCode!).Distinct().ToList();
            PostByCode = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == key && threadCodes.Contains(p.Code)).ToDictionaryAsync(p => p.Code);
        }
        if (Tab == "notices")
            Notices = await db.SocialNotices.AsNoTracking().Where(n => n.ClientId == cid && n.Platform == key).OrderByDescending(n => n.At ?? n.SeenAt).Take(300).ToListAsync();
        if (Tab == "trend")
        {
            Trends = await db.SocialTrends.AsNoTracking().Where(t => t.ClientId == cid && t.Platform == key).OrderByDescending(t => t.CreatedAt).Take(20).ToListAsync();
            Drafts = await db.SocialDrafts.AsNoTracking().Where(d => d.ClientId == cid && d.Platform == key).OrderByDescending(d => d.CreatedAt).Take(30).ToListAsync();
            var codes = Drafts.Where(d => d.ReplyToCode != null).Select(d => d.ReplyToCode!).Append(SocialService.Code(ReplyTo) ?? "").Distinct().ToList();
            PostByCode = await db.SocialPosts.AsNoTracking().Where(p => p.ClientId == cid && p.Platform == key && codes.Contains(p.Code)).ToDictionaryAsync(p => p.Code);
        }
    }

    public string RoleName(int id) => Roles.FirstOrDefault(r => r.Id == id).Name ?? "（已刪除的角色）";

    /// <summary>一個帳號的設定：追蹤、自己的帳號、對應的角色、標籤。</summary>
    public async Task<IActionResult> OnPostAccountAsync(int clientId, int id, bool tracked, bool isMe, int? roleId, string? tagText)
    {
        if (!Resolve()) return NotFound();
        ClientId = clientId;
        var a = await db.SocialAccounts.FirstOrDefaultAsync(x => x.Id == id && x.ClientId == clientId && x.Platform == Info.Key);
        if (a == null) return Redirect(Here("accounts"));
        a.Tracked = tracked;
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
