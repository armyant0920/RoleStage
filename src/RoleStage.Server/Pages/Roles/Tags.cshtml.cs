using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

/// <summary>管理角色標籤：新增、改名、換顏色、刪除（刪除只是拿掉分類，角色本身不受影響）。</summary>
public class TagsModel(TagService tags) : PageModel
{
    public List<TagInfo> Tags = [];

    public async Task OnGetAsync() => Tags = await tags.ListAsync(HttpContext.RequestAborted);

    public async Task<IActionResult> OnPostCreateAsync(string name, string? color)
        => await Run(async ct => { var t = await tags.CreateAsync(name, color, ct); return "已新增標籤「" + t.Name + "」"; });

    public async Task<IActionResult> OnPostUpdateAsync(int id, string name, string color)
        => await Run(async ct => { await tags.UpdateAsync(id, name, color, ct); return "已更新標籤「" + name.Trim() + "」"; });

    public async Task<IActionResult> OnPostDeleteAsync(int id)
        => await Run(async ct => { var t = await tags.DeleteAsync(id, ct); return "已刪除標籤「" + t.Name + "」（角色本身不受影響）"; });

    private async Task<IActionResult> Run(Func<CancellationToken, Task<string>> f)
    {
        try { TempData["Flash"] = await f(HttpContext.RequestAborted); }
        catch (StageException e) { TempData["FlashErr"] = e.Message; }
        return Redirect("/roles/tags");
    }

    public static IEnumerable<string> Colors => Tag.Colors;
}
