using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Stages;

public class IndexModel(RoleStageDb db, StageService stages) : PageModel
{
    public sealed record Row(int Id, string Name, string? ExternalRef, string? ClientName, StageStatus Status, string Roles, int Messages, DateTime? LastAt);

    public List<Row> Stages = [];
    public List<Role> AllRoles = [];
    public string? Error;

    /// <summary>試聊場次裡代表管理員的真人編號。</summary>
    public const string HostHumanId = "host";

    public async Task OnGetAsync()
    {
        var clients = await db.ApiClients.ToDictionaryAsync(c => c.Id, c => c.Name);
        var list = await db.Stages.AsNoTracking().Include(s => s.Roles).ThenInclude(r => r.Role).AsSplitQuery()
            .OrderByDescending(s => s.UpdatedAt).Take(300).ToListAsync();
        var ids = list.Select(s => s.Id).ToList();
        var counts = await db.StageMessages.Where(m => ids.Contains(m.StageId) && !m.HostOnly).GroupBy(m => m.StageId)
            .Select(g => new { g.Key, N = g.Count(), Last = g.Max(m => m.CreatedAt) }).ToDictionaryAsync(x => x.Key);
        Stages = list.Select(s => new Row(s.Id, s.Name, s.ExternalRef, s.ClientId is int c && clients.TryGetValue(c, out var n) ? n : null, s.Status,
            string.Join("、", s.Roles.OrderBy(r => r.Position).Select(r => r.Role.Name)),
            counts.TryGetValue(s.Id, out var x) ? x.N : 0, counts.TryGetValue(s.Id, out var y) ? y.Last : s.UpdatedAt)).ToList();
        AllRoles = await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync();
    }

    public async Task<IActionResult> OnPostCreateAsync(string? name, string? topic, string? humanName, string? humanIdentity, int[] roleIds)
    {
        var ct = HttpContext.RequestAborted;
        var s = await stages.CreateAsync(null, name ?? "", topic, null, roleIds, ct);
        s.HostExternalId = HostHumanId;
        await stages.SaveAsync(s, ct);
        await stages.UpsertHumanAsync(s, new HumanInput(HostHumanId, string.IsNullOrWhiteSpace(humanName) ? "主持人" : humanName, humanIdentity ?? ""), ct);
        return Redirect("/host/" + s.Id);
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        try
        {
            await stages.DeleteAsync(await stages.GetAsync(id, null, HttpContext.RequestAborted), HttpContext.RequestAborted);
            TempData["Flash"] = "已刪除";
        }
        catch (StageException e)
        {
            TempData["FlashErr"] = e.Message;
        }
        return Redirect("/stages");
    }
}
