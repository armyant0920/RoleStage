using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleStage.Data;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Pages.Stages;

/// <summary>
/// 匯入引導：給其他 AI 看的場景檔格式（docs/import-guide.md）。可以附上角色庫的角色名稱，讓 AI 直接引用已有的角色。
/// 只附名稱與別名，不附人格、記憶等設定。
/// </summary>
public class ImportGuideModel(RoleStageDb db) : PageModel
{
    public static string Guide => Guides.Scene;
    public string Text = "";
    [BindProperty(SupportsGet = true)] public bool Roles { get; set; }

    public async Task<IActionResult> OnGetAsync(bool download = false)
    {
        Text = Guide;
        if (Roles) Text += await Guides.RoleNamesAsync(db, "這些角色已經在使用者的角色庫裡，要用的話直接在 rooms 裡寫名字，**不要**再寫進 roles：");
        if (download) return File(System.Text.Encoding.UTF8.GetBytes(Text), "text/markdown; charset=utf-8", "rolestage-import-guide.md");
        return Page();
    }
}
