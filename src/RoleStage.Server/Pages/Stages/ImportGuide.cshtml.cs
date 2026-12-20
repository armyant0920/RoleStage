using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;

namespace RoleStage.Server.Pages.Stages;

/// <summary>
/// 匯入引導：給其他 AI 看的場景檔格式（docs/import-guide.md）。可以附上角色庫的角色名稱，讓 AI 直接引用已有的角色。
/// 只附名稱與別名，不附人格、記憶等設定。
/// </summary>
public class ImportGuideModel(RoleStageDb db) : PageModel
{
    public static string Guide { get; } = Load();
    public string Text = "";
    [BindProperty(SupportsGet = true)] public bool Roles { get; set; }

    private static string Load()
    {
        using var s = typeof(ImportGuideModel).Assembly.GetManifestResourceStream("ImportGuide.md")!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    public async Task<IActionResult> OnGetAsync(bool download = false)
    {
        Text = Guide;
        if (Roles)
        {
            var list = await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync();
            Text += "\n## 角色庫已有的角色\n\n這些角色已經在使用者的角色庫裡，要用的話直接在 rooms 裡寫名字，**不要**再寫進 roles：\n\n"
                + (list.Count == 0 ? "（目前沒有）\n" : string.Concat(list.Select(r => "- " + r.Name + (r.AliasList().Any() ? "（別名：" + string.Join("、", r.AliasList()) + "）" : "") + "\n")));
        }
        if (download) return File(System.Text.Encoding.UTF8.GetBytes(Text), "text/markdown; charset=utf-8", "rolestage-import-guide.md");
        return Page();
    }
}
