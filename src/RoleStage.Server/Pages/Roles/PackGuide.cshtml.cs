using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleStage.Data;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Pages.Roles;

/// <summary>
/// 角色包引導：給其他 AI 看的角色包格式（docs/role-pack-guide.md）。可以附上角色庫的角色名稱，
/// 讓 AI 補充既有角色時用同一個名字、新角色避開重名。只附名稱與別名，不附人格、記憶等設定。
/// </summary>
public class PackGuideModel(RoleStageDb db) : PageModel
{
    public string Text = "";
    [BindProperty(SupportsGet = true)] public bool Roles { get; set; }

    public async Task<IActionResult> OnGetAsync(bool download = false)
    {
        Text = Guides.RolePack;
        if (Roles) Text += await Guides.RoleNamesAsync(db, "這些角色已經在使用者的角色庫裡。要補充其中某人時，`name` 用這裡的名字；新角色請避開這些名字和別名，免得被當成同一個人。");
        if (download) return File(System.Text.Encoding.UTF8.GetBytes(Text), "text/markdown; charset=utf-8", "rolestage-role-pack-guide.md");
        return Page();
    }
}
