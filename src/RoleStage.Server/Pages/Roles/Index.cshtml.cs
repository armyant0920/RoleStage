using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

/// <summary>角色庫：搜尋、依標籤篩選（比照 ChatNow：選多個時符合任一個）、批次匯出、貼標籤、刪除。</summary>
public class IndexModel(RoleStageDb db, RoleLibrary lib, TagService tags, TimeProvider time) : PageModel
{
    public List<Role> Roles = [];
    public List<TagInfo> Tags = [];
    public Dictionary<int, List<(int StageId, bool Open)>> StagesOf = [];
    public string? Error;

    public async Task OnGetAsync()
    {
        Roles = await db.Roles.AsNoTracking().Include(r => r.Tags).OrderBy(r => r.Name).ToListAsync();
        Tags = await tags.ListAsync(HttpContext.RequestAborted);
        StagesOf = await lib.StagesOfRolesAsync(HttpContext.RequestAborted);
    }

    public (int All, int Open) CountOf(int roleId) => StagesOf.TryGetValue(roleId, out var c) ? (c.Count, c.Count(x => x.Open)) : (0, 0);

    /// <summary>給刪除前的確認：參加的場次編號，進行中的加上 *。</summary>
    public string StageList(int roleId) => StagesOf.TryGetValue(roleId, out var c) ? string.Join(",", c.Select(x => x.StageId + (x.Open ? "*" : ""))) : "";

    /// <summary>匯出勾選的角色（畫面上沒有勾選時，送來的是目前篩選出的角色）。</summary>
    public async Task<IActionResult> OnPostExportAsync(int[] ids, bool includeMemory)
    {
        var q = db.Roles.AsNoTracking().Include(r => r.Tags).AsQueryable();
        if (ids.Length > 0) q = q.Where(r => ids.Contains(r.Id));
        var roles = await q.OrderBy(r => r.Name).ToListAsync();
        var names = await db.Tags.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name);
        var json = RoleLibrary.Export(roles, includeMemory, time.GetUtcNow().UtcDateTime, r => r.Tags.Select(t => names.GetValueOrDefault(t.TagId, "")).Where(n => n.Length > 0).Order());
        return File(Encoding.UTF8.GetBytes(json), "application/json", $"roles-{time.GetUtcNow():yyyyMMdd-HHmm}.json");
    }

    public async Task<IActionResult> OnPostDeleteAsync(int[] ids, string? back)
    {
        if (ids.Length == 0) { TempData["FlashErr"] = "請先勾選要刪除的角色"; return Back(back); }
        var (names, stageIds) = await lib.DeleteAsync(ids, HttpContext.RequestAborted);
        TempData["Flash"] = "已刪除 " + names.Count + " 個角色：" + string.Join("、", names) + (stageIds.Count > 0 ? "。他們已從 " + stageIds.Count + " 個場次中移除，已發過的訊息保留" : "") + "。";
        return Back(back);
    }

    /// <summary>批次替勾選的角色加上或拿掉一個標籤。</summary>
    public async Task<IActionResult> OnPostTagAsync(int[] ids, int tagId, string mode, string? back)
    {
        if (ids.Length == 0) { TempData["FlashErr"] = "請先勾選角色"; return Back(back); }
        if (tagId == 0) { TempData["FlashErr"] = "請選擇標籤"; return Back(back); }
        try
        {
            var add = mode != "remove";
            var n = await tags.ApplyAsync(tagId, ids, add, HttpContext.RequestAborted);
            var name = await db.Tags.Where(t => t.Id == tagId).Select(t => t.Name).FirstAsync();
            TempData["Flash"] = (add ? "已替 " + n + " 個角色加上標籤「" : "已從 " + n + " 個角色拿掉標籤「") + name + "」" + (n < ids.Length ? "（其他 " + (ids.Length - n) + " 個本來就" + (add ? "有" : "沒有") + "）" : "") + "。";
        }
        catch (StageException e) { TempData["FlashErr"] = e.Message; }
        return Back(back);
    }

    /// <summary>回到原本的篩選條件。</summary>
    private RedirectResult Back(string? back) => Redirect(back is { Length: > 0 } b && b.StartsWith("/roles", StringComparison.Ordinal) && !b.StartsWith("//", StringComparison.Ordinal) ? b : "/roles");
}
