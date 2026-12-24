using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Relay;

/// <summary>
/// 從對話學習：把選的 Team+ 對話整理成對話紀錄，交給「匯入對話」分析每個發言者，
/// 再由使用者逐一決定整合進分身（自己）、整合進既有角色、新建角色或略過。分析與整合沿用和成品一致的提示。
/// </summary>
public class LearnModel(RoleStageDb db, PendingImports pending, RoleStage.Server.Relay.RelayLearn learn) : PageModel
{
    /// <summary>Count：可以學的訊息；Mine：其中你自己打的；Ai：分身代答的（不拿來學）。</summary>
    public sealed record Row(int Id, string Name, bool IsGroup, RelayMode Mode, int Count, int Mine, int Ai, List<string> Tags, int Order);

    /// <summary>這些對話用過的標籤（篩選用）。</summary>
    public List<string> AllTags => Rows.SelectMany(r => r.Tags).DistinctBy(t => t.ToLowerInvariant()).Order(StringComparer.Ordinal).ToList();

    public const int PerConversation = RoleStage.Server.Relay.RelayLearn.PerConversation;

    public List<Row> Rows = [];
    public RelayProfile? Profile;
    public string? PersonaName;
    [BindProperty(SupportsGet = true)] public int? ClientId { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadAsync();
        return Profile == null ? Redirect("/relay") : Page();
    }

    private async Task LoadAsync()
    {
        Profile = ClientId is int cid ? await db.RelayProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.ClientId == cid)
            : await db.RelayProfiles.AsNoTracking().OrderBy(p => p.ClientId).FirstOrDefaultAsync();
        if (Profile == null) return;
        ClientId = Profile.ClientId;
        PersonaName = Profile.RoleId is int rid ? await db.Roles.Where(r => r.Id == rid).Select(r => r.Name).FirstOrDefaultAsync() : null;
        var convs = await db.RelayConversations.AsNoTracking().Where(c => c.ClientId == Profile.ClientId && c.StageId != null).ToListAsync();
        var ids = convs.Select(c => c.StageId!.Value).ToList();
        var counts = await db.StageMessages.AsNoTracking()
            .Where(m => ids.Contains(m.StageId) && !m.HostOnly && m.RetractedAt == null && (m.Kind == MessageKind.Human || m.Kind == MessageKind.Role))
            .GroupBy(m => m.StageId).Select(g => new
            {
                g.Key,
                Ai = g.Count(m => m.Kind == MessageKind.Role && !m.Puppet && m.OutboundState != OutboundState.None),
                Mine = g.Count(m => m.Kind == MessageKind.Role && (m.Puppet || m.OutboundState == OutboundState.None)),
                Human = g.Count(m => m.Kind == MessageKind.Human),
            }).ToListAsync();
        Rows = convs.Select(c => (c, n: counts.FirstOrDefault(x => x.Key == c.StageId)))
            .Where(x => x.n != null && x.n.Human + x.n.Mine > 0)
            .Select(x => new Row(x.c.Id, x.c.Name, x.c.IsGroup, x.c.Mode, x.n!.Human + x.n.Mine, x.n.Mine, x.n.Ai, x.c.TagList().ToList(), x.c.ListOrder))
            .OrderByDescending(r => r.Mine).ThenByDescending(r => r.Count).ToList();
    }

    public async Task<IActionResult> OnPostAsync(int[] ids)
    {
        await LoadAsync();
        if (Profile == null) return Redirect("/relay");
        var chosen = await db.RelayConversations.AsNoTracking().Where(c => c.ClientId == Profile.ClientId && ids.Contains(c.Id) && c.StageId != null).ToListAsync();
        if (chosen.Count == 0) { TempData["FlashErr"] = "請至少勾選一個對話"; return Redirect("/relay/learn?clientId=" + Profile.ClientId); }
        var profile = await db.RelayProfiles.FirstAsync(p => p.ClientId == Profile.ClientId);
        var me = await learn.MeLabelAsync(profile, HttpContext.RequestAborted);
        var sb = new StringBuilder();
        foreach (var c in chosen)
        {
            var msgs = (await learn.Material(c.StageId!.Value).OrderByDescending(m => m.Seq).Take(PerConversation).ToListAsync()).OrderBy(m => m.Seq).ToList();
            RoleStage.Server.Relay.RelayLearn.Append(sb, c, msgs, me);
        }
        return Redirect("/roles/convert?pending=" + pending.Put(RoleStage.Server.Relay.RelayLearn.Clip(sb.ToString())));
    }
}
