using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Relay;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Relay;

/// <summary>代答的收件匣：整體設定（分身、暫停、上限）、等待決定的草稿、對話與規則。</summary>
public class IndexModel(RoleStageDb db, RelayService relay, RelayLearn learn, TimeProvider time) : PageModel
{
    public List<ApiClient> Clients = [];
    public ApiClient? Client;
    public RelayProfile? Profile;
    public List<RelayConversation> Conversations = [];
    public RelayOutbox? Outbox;
    public List<(int Id, string Name)> Roles = [];
    public DateTime Now => time.GetUtcNow().UtcDateTime;

    [BindProperty(SupportsGet = true)] public int? ClientId { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadAsync();
        return Page();
    }

    private async Task LoadAsync()
    {
        var withProfile = await db.RelayProfiles.AsNoTracking().Select(p => p.ClientId).ToListAsync();
        Clients = await db.ApiClients.AsNoTracking().Where(c => withProfile.Contains(c.Id)).OrderBy(c => c.Name).ToListAsync();
        Client = Clients.FirstOrDefault(c => c.Id == ClientId) ?? Clients.FirstOrDefault();
        Roles = (await db.Roles.AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Id, r.Name }).ToListAsync()).Select(r => (r.Id, r.Name)).ToList();
        if (Client == null) return;
        ClientId = Client.Id;
        Profile = await db.RelayProfiles.AsNoTracking().FirstAsync(p => p.ClientId == Client.Id);
        Conversations = await db.RelayConversations.AsNoTracking().Where(c => c.ClientId == Client.Id)
            .OrderByDescending(c => c.Mode == RelayMode.Auto || c.Mode == RelayMode.Draft || c.Mode == RelayMode.ReadOnly)
            .ThenBy(c => c.Mode == RelayMode.Ignore).ThenBy(c => c.ListOrder).ToListAsync();
        AllTags = Conversations.SelectMany(c => c.TagList()).DistinctBy(t => t.ToLowerInvariant()).Order(StringComparer.Ordinal).ToList();
        Outbox = await relay.OutboxAsync(Client.Id, HttpContext.RequestAborted);
        var hasPersona = Profile.RoleId is int rid && await db.Roles.AnyAsync(r => r.Id == rid);
        Suggestions = await db.RelaySuggestions.AsNoTracking().Where(s => s.ClientId == Client.Id && s.Status == RelaySuggestionStatus.New).OrderBy(s => s.Id).ToListAsync();
        Activity = await relay.ActivityAsync(Conversations.Where(c => RelayModes.Reads(c.Mode)).ToList(), Profile, hasPersona, HttpContext.RequestAborted);
    }

    /// <summary>這個使用者的對話用過的所有標籤。</summary>
    public List<string> AllTags = [];

    /// <summary>還沒處理的學習建議。</summary>
    public List<RelaySuggestion> Suggestions = [];
    [BindProperty(SupportsGet = true)] public string? Msg { get; set; }
    /// <summary>分頁：conv（對話，預設）、drafts、learn、settings。</summary>
    [BindProperty(SupportsGet = true, Name = "tab")] public string? TabArg { get; set; }
    public string Tab => TabArg is "drafts" or "learn" or "settings" ? TabArg : !string.IsNullOrEmpty(Msg) ? "learn" : "conv";

    /// <summary>會讀的對話現在的狀況（key → 說明）。</summary>
    public Dictionary<string, string> Activity = [];

    /// <summary>現在就準備一次學習建議（不管新訊息夠不夠多）。</summary>
    public async Task<IActionResult> OnPostLearnNowAsync(int clientId)
    {
        try
        {
            var s = await learn.PrepareAsync(clientId, HttpContext.RequestAborted, force: true);
            if (s != null) TempData["Flash"] = "學習建議準備好了，請在下面確認";
            else TempData["FlashErr"] = "沒有準備：還有沒處理的學習建議，或沒有新的訊息可以學（分身代答的不算）";
        }
        catch (StageException e) { TempData["FlashErr"] = e.Message; }
        return Redirect("/relay?clientId=" + clientId + "&tab=learn");
    }

    public async Task<IActionResult> OnPostDismissAsync(int clientId, int id)
    {
        var s = await db.RelaySuggestions.FirstOrDefaultAsync(x => x.Id == id && x.ClientId == clientId);
        if (s is { Status: RelaySuggestionStatus.New })
        {
            s.Status = RelaySuggestionStatus.Dismissed;
            s.DoneAt = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
            TempData["Flash"] = "已略過這個學習建議（那些訊息之後不會再被準備成建議）";
        }
        return Redirect("/relay?clientId=" + clientId + "&tab=learn");
    }

    public async Task<IActionResult> OnPostSettingsAsync(int clientId, int? roleId, int autoDelaySeconds, int hourlyCap, bool paused, bool autoLearn)
    {
        var p = await relay.ProfileAsync(clientId, HttpContext.RequestAborted);
        p.RoleId = roleId is int r && await db.Roles.AnyAsync(x => x.Id == r) ? r : null;
        p.AutoDelaySeconds = Math.Clamp(autoDelaySeconds, 0, 300);
        p.HourlyCap = Math.Clamp(hourlyCap, 0, 500);
        p.Paused = paused;
        p.LearnOff = !autoLearn;
        await db.SaveChangesAsync();
        TempData["Flash"] = paused ? "已儲存；代答暫停中" : "已儲存代答設定";
        return Redirect("/relay?clientId=" + clientId + "&tab=settings");
    }

    /// <summary>勾選的對話一次設定處理方式、加或移除標籤。</summary>
    public async Task<IActionResult> OnPostBatchAsync(int clientId, int[] ids, string act, RelayMode? mode, string? tag)
    {
        var list = await db.RelayConversations.Where(c => c.ClientId == clientId && ids.Contains(c.Id)).ToListAsync();
        if (list.Count == 0) { TempData["FlashErr"] = "請先勾選對話"; return Redirect("/relay?clientId=" + clientId); }
        tag = (tag ?? "").Trim();
        if (tag.Length > RelayConversation.MaxTagLength) tag = tag[..RelayConversation.MaxTagLength];
        switch (act)
        {
            case "mode" when mode is RelayMode picked && Enum.IsDefined(picked):
                var m = picked;
                foreach (var c in list)
                {
                    c.Mode = m;
                    if (m == RelayMode.Ignore) (c.Preview, c.PreviewTime, c.Unread) = ("", "", 0);
                }
                TempData["Flash"] = list.Count + " 個對話設成「" + RelayModes.Of(m).Name + "」";
                break;
            case "addtag" when tag.Length > 0:
                var full = list.Count(c => c.TagList().Count() >= RelayConversation.MaxTags && !c.TagList().Contains(tag, StringComparer.OrdinalIgnoreCase));
                foreach (var c in list) c.Tags = RelayConversation.NormalizeTags(c.TagList().Append(tag));
                TempData["Flash"] = list.Count + " 個對話加上標籤「" + tag + "」" + (full > 0 ? "（其中 " + full + " 個已經有 " + RelayConversation.MaxTags + " 個標籤，沒有加上）" : "");
                break;
            case "removetag" when tag.Length > 0:
                foreach (var c in list) c.Tags = RelayConversation.NormalizeTags(c.TagList().Where(t => !t.Equals(tag, StringComparison.OrdinalIgnoreCase)));
                TempData["Flash"] = list.Count + " 個對話移除標籤「" + tag + "」";
                break;
            default:
                TempData["FlashErr"] = act == "mode" ? "請先選要設成哪一種處理方式" : "請輸入標籤";
                return Redirect("/relay?clientId=" + clientId);
        }
        await db.SaveChangesAsync();
        return Redirect("/relay?clientId=" + clientId);
    }

    public async Task<IActionResult> OnPostModeAsync(int id, RelayMode mode)
    {
        var c = await db.RelayConversations.FirstOrDefaultAsync(x => x.Id == id);
        if (c == null) return NotFound();
        c.Mode = Enum.IsDefined(mode) ? mode : RelayMode.Record;
        await db.SaveChangesAsync();
        return Redirect("/relay?clientId=" + c.ClientId);
    }

    public async Task<IActionResult> OnPostDraftAsync(int clientId, long id, string act, string? text)
    {
        try
        {
            if (act == "send") await relay.ApproveAsync(clientId, id, text, HttpContext.RequestAborted);
            else await relay.RejectAsync(clientId, id, HttpContext.RequestAborted);
            TempData["Flash"] = act == "send" ? "已核准，擴充功能會送出" : "已刪掉這則草稿";
        }
        catch (StageException e) { TempData["FlashErr"] = e.Message; }
        return Redirect("/relay?clientId=" + clientId + "&tab=drafts");
    }

    public static string ModeName(RelayMode m) => RelayModes.Of(m).Name;
}
