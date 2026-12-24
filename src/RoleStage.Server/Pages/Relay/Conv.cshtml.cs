using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Pages.Relay;

/// <summary>一個代答對話的規則與讀到的訊息。</summary>
public class ConvModel(RoleStageDb db) : PageModel
{
    public RelayConversation Conv = null!;
    public List<StageMessage> Messages = [];
    public List<(int Id, string Name)> Roles = [];
    public string? Error;

    [BindProperty] public RelayMode Mode { get; set; }
    [BindProperty] public string? Include { get; set; }
    [BindProperty] public string? Exclude { get; set; }
    [BindProperty] public bool MentionOnly { get; set; }
    [BindProperty] public string? Hours { get; set; }
    [BindProperty] public int? RoleId { get; set; }
    [BindProperty] public bool NoMemory { get; set; }
    /// <summary>標籤，以逗號或頓號分開。</summary>
    [BindProperty] public string? TagText { get; set; }

    private async Task<bool> LoadAsync(int id)
    {
        var c = await db.RelayConversations.FirstOrDefaultAsync(x => x.Id == id);
        if (c == null) return false;
        Conv = c;
        Roles = (await db.Roles.AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Id, r.Name }).ToListAsync()).Select(r => (r.Id, r.Name)).ToList();
        if (c.StageId is int sid)
            Messages = (await db.StageMessages.AsNoTracking().Where(m => m.StageId == sid && (!m.HostOnly || m.Kind == MessageKind.System))
                .OrderByDescending(m => m.Seq).Take(60).ToListAsync()).OrderBy(m => m.Seq).ToList();
        return true;
    }

    public async Task<IActionResult> OnGetAsync(int id)
    {
        if (!await LoadAsync(id)) return NotFound();
        (Mode, Include, Exclude, MentionOnly, Hours, RoleId, NoMemory) = (Conv.Mode, Conv.Include, Conv.Exclude, Conv.MentionOnly, Conv.ReplyHours, Conv.RoleId, Conv.NoMemory);
        TagText = string.Join("、", Conv.TagList());
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int id)
    {
        if (!await LoadAsync(id)) return NotFound();
        var hours = (Hours ?? "").Trim();
        ReplyHours.Parse(hours, out var err);
        if (err != null || hours.Length > ReplyHours.MaxLength) { Error = "回覆時段：" + (err ?? "最多 300 個字"); return Page(); }
        Conv.Mode = Enum.IsDefined(Mode) ? Mode : RelayMode.Record;
        Conv.Include = TextUtil.Clip((Include ?? "").Trim(), 500);
        Conv.Exclude = TextUtil.Clip((Exclude ?? "").Trim(), 500);
        Conv.MentionOnly = MentionOnly;
        Conv.ReplyHours = hours;
        Conv.RoleId = RoleId is int r && Roles.Any(x => x.Id == r) ? r : null;
        Conv.NoMemory = NoMemory;
        Conv.Tags = RelayConversation.NormalizeTags((TagText ?? "").Split(new[] { ',', '，', '、', '\n' }));
        if (Conv.Mode == RelayMode.Ignore) (Conv.Preview, Conv.PreviewTime, Conv.Unread) = ("", "", 0);
        await db.SaveChangesAsync();
        TempData["Flash"] = "已儲存「" + Conv.Name + "」的規則";
        return Redirect("/relay/conv/" + id);
    }
}
