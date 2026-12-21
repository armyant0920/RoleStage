using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Stages;

/// <summary>
/// 場景設定（成品的「開新聊天室」與「場景設定」）：新場次只有管理員能建；既有場次的主持人也能改。
/// 表單由 setup.js 畫出，送出時整份設定以 JSON 放在 Data 欄位。
/// </summary>
public class SetupModel(RoleStageDb db, StageService stages) : PageModel
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public int? Id;
    public string Title = "開新場次";
    public string BootJson = "{}";
    public string? Error;
    [BindProperty] public string? Data { get; set; }
    [BindProperty] public string? Act { get; set; }

    private bool Allowed(int? id) => id == null ? User.IsAdmin() : User.CanHost(id.Value);

    public async Task<IActionResult> OnGetAsync(int? id, string? tpl)
    {
        if (!Allowed(id)) return User.Identity?.IsAuthenticated == true ? NotFound() : Redirect("/login?ReturnUrl=" + Uri.EscapeDataString(Request.Path));
        return await PageAsync(id, null, tpl);
    }

    private async Task<IActionResult> PageAsync(int? id, StageSetup? draft, string? tpl = null)
    {
        Id = id;
        var tagList = await db.Tags.AsNoTracking().OrderBy(t => t.Name).Select(t => new { t.Id, t.Name, t.Color }).ToListAsync();
        var tagName = tagList.ToDictionary(t => t.Id, t => t.Name);
        // 挑參與者時可以看角色的設定：管理員看得到全部；主持人只看得到這一場已經有的角色（他本來就看得到的）
        var inStage = id == null ? [] : await db.StageRoles.Where(x => x.StageId == id).Select(x => x.RoleId).ToListAsync();
        var admin = User.IsAdmin();
        var roles = (await db.Roles.AsNoTracking().Include(r => r.Tags).OrderBy(r => r.Name).ToListAsync())
            .Select(r => new
            {
                r.Id, r.Name, r.Color, aliases = r.Aliases, tagIds = r.Tags.Select(t => t.TagId).ToArray(), tagNames = string.Join(" ", r.Tags.Select(t => tagName.GetValueOrDefault(t.TagId, ""))),
                info = admin || inStage.Contains(r.Id) ? new { r.Persona, r.Skills, r.Style, r.Memory, r.Tier } : null,
            }).ToList();
        var providers = await db.AiProviders.AsNoTracking().OrderBy(p => p.Name).Select(p => new { p.Id, p.Name, p.IsDefault }).ToListAsync();
        object? stage = null;
        if (id != null)
        {
            var s = await stages.GetAsync(id.Value, null, HttpContext.RequestAborted);
            Title = "場景設定：" + s.Name;
            var host = s.Humans.FirstOrDefault(h => h.ExternalId == (s.HostExternalId ?? StageService.HostHumanId)) ?? s.Humans.FirstOrDefault(h => h.ExternalId == StageService.HostHumanId);
            draft ??= new StageSetup
            {
                Name = s.Name, Topic = s.Topic, Spectate = s.Spectate, HostName = host?.Name ?? "", HostAs = host?.Identity ?? "",
                RoleIds = s.Roles.OrderBy(r => r.Position).Select(r => r.RoleId).ToList(),
                Docs = s.Documents.OrderBy(d => d.Position).Select(d => new SetupDoc { Title = d.Title, Text = d.Text, All = d.VisibleToAll, Vis = d.VisibleRoleIdList().ToList(), Imgs = ImageIdList.Parse(d.ImageIds).ToList() }).ToList(),
                Briefs = s.Roles.ToDictionary(r => r.RoleId, r => r.Brief),
                MaxTurns = s.MaxTurns, QuietSec = s.QuietSeconds, Pacing = s.Pacing, ThinkLite = s.ThinkLite, ThoughtsOn = s.ThoughtsOn, LimitMin = s.LimitMinutes,
                Goal = s.Goal, GoalAuto = s.GoalAuto, ProviderId = s.AiProviderId,
            };
            stage = new { s.Id, s.Name, client = s.ClientId != null, humans = s.Humans.Count, channel = s.Channel.ToString() };
        }
        draft ??= new StageSetup { Name = "新的討論", RoleIds = roles.Select(r => r.Id).ToList() };
        BootJson = JsonSerializer.Serialize(new
        {
            mode = id == null ? "new" : "edit", admin, stage, roles, tags = tagList, providers, templates = StageTemplates.All, draft, tpl,
        }, Json).Replace("<", "\\u003c");
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id)
    {
        var ct = HttpContext.RequestAborted;
        if (!Allowed(id)) return NotFound();
        StageSetup? d;
        try { d = JsonSerializer.Deserialize<StageSetup>(Data ?? "", Json); }
        catch (JsonException) { d = null; }
        if (d == null) { Error = "表單內容不正確，請重新整理再試一次"; return await PageAsync(id, null); }
        try
        {
            if (id == null)
            {
                var s = await stages.ApplySetupAsync(null, d, ct);
                return Redirect("/host/" + s.Id);
            }
            var cur = await stages.GetAsync(id.Value, null, ct);
            if (Act == "saveas")
            {
                if (!User.IsAdmin()) return NotFound();
                if (d.Name.Trim() == cur.Name) d.Name = cur.Name + "（副本）";
                var copy = await stages.ApplySetupAsync(null, d, ct);
                if (cur.ClientId != null) { copy.ClientId = cur.ClientId; await db.SaveChangesAsync(ct); }
                TempData["Flash"] = "已另存成「" + copy.Name + "」，原本的場次沒有改動";
                return Redirect("/host/" + copy.Id);
            }
            await stages.ApplySetupAsync(cur, d, ct);
            TempData["Flash"] = "已儲存場景設定";
            return Redirect("/host/" + cur.Id);
        }
        catch (StageException e)
        {
            Error = e.Message;
            return await PageAsync(id, d);
        }
    }
}
