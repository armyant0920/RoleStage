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
public class LearnModel(RoleStageDb db, PendingImports pending, RoleLibrary lib) : PageModel
{
    public sealed record Row(int Id, string Name, bool IsGroup, RelayMode Mode, int Count, int Mine);

    /// <summary>每個對話最多帶最近幾則。</summary>
    public const int PerConversation = 300;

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
            .GroupBy(m => m.StageId).Select(g => new { g.Key, All = g.Count(), Mine = g.Count(m => m.Kind == MessageKind.Role) }).ToListAsync();
        Rows = convs.Select(c => (c, n: counts.FirstOrDefault(x => x.Key == c.StageId)))
            .Where(x => x.n != null && x.n.All > 0)
            .Select(x => new Row(x.c.Id, x.c.Name, x.c.IsGroup, x.c.Mode, x.n!.All, x.n.Mine))
            .OrderByDescending(r => r.Mine).ThenByDescending(r => r.Count).ToList();
    }

    public async Task<IActionResult> OnPostAsync(int[] ids)
    {
        await LoadAsync();
        if (Profile == null) return Redirect("/relay");
        var chosen = await db.RelayConversations.AsNoTracking().Where(c => c.ClientId == Profile.ClientId && ids.Contains(c.Id) && c.StageId != null).ToListAsync();
        if (chosen.Count == 0) { TempData["FlashErr"] = "請至少勾選一個對話"; return Redirect("/relay/learn?clientId=" + Profile.ClientId); }
        // 自己的發言以你在 Team+ 的名字標示；分身加上這個別名，分析出來的「你」就會對到分身
        var me = Profile.MeName.Length > 0 ? Profile.MeName : PersonaName ?? "我";
        if (Profile.RoleId is int rid && Profile.MeName.Length > 0)
        {
            var persona = await db.Roles.FirstOrDefaultAsync(r => r.Id == rid);
            if (persona != null && persona.Name != Profile.MeName && !persona.AliasList().Contains(Profile.MeName))
            {
                persona.Aliases = string.Join("\n", persona.AliasList().Append(Profile.MeName));
                await lib.SaveAsync(persona, HttpContext.RequestAborted);
            }
        }
        var sb = new StringBuilder();
        foreach (var c in chosen)
        {
            var msgs = (await db.StageMessages.AsNoTracking()
                .Where(m => m.StageId == c.StageId && !m.HostOnly && m.RetractedAt == null && (m.Kind == MessageKind.Human || m.Kind == MessageKind.Role))
                .OrderByDescending(m => m.Seq).Take(PerConversation).ToListAsync()).OrderBy(m => m.Seq).ToList();
            sb.Append("【Team+ ").Append(c.IsGroup ? "群組" : "私訊").Append("：").Append(c.Name).Append("】\n");
            foreach (var m in msgs) sb.Append(m.Kind == MessageKind.Role ? me : m.SpeakerName).Append('：').Append(m.Text.Replace("\n", " ")).Append('\n');
            sb.Append('\n');
        }
        var text = sb.ToString();
        if (text.Length > Pages.Roles.ConvertModel.MaxChars) text = text[^Pages.Roles.ConvertModel.MaxChars..];
        return Redirect("/roles/convert?pending=" + pending.Put(text));
    }
}
