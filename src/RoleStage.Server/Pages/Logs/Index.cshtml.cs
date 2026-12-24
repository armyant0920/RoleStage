using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Pages.Logs;

public class IndexModel(RoleStageDb db) : PageModel
{
    public const int PageSize = 100;
    [BindProperty(SupportsGet = true)] public int? Stage { get; set; }
    [BindProperty(SupportsGet = true)] public PromptPurpose? Purpose { get; set; }
    [BindProperty(SupportsGet = true)] public bool Errors { get; set; }
    [BindProperty(SupportsGet = true, Name = "leaks")] public bool LeaksOnly { get; set; }
    [BindProperty(SupportsGet = true)] public long? Before { get; set; }
    public List<PromptLog> Items = [];
    public Dictionary<int, string> RoleNames = [];

    public static string PurposeName(PromptPurpose p) => p switch
    {
        PromptPurpose.Role => "角色", PromptPurpose.Judge => "目標判定", PromptPurpose.Recap => "前情提要",
        PromptPurpose.Memory => "記憶草稿", PromptPurpose.Condense => "整理記憶", PromptPurpose.Report => "觀察報告",
        PromptPurpose.Analyze => "分析對話", PromptPurpose.Merge => "整合角色", PromptPurpose.Trend => "趨勢分析", PromptPurpose.Rehearse => "預演", _ => "測試",
    };

    /// <summary>自動更新：比 after 新的紀錄（同樣的篩選條件），只回傳表格的列。</summary>
    public async Task<IActionResult> OnGetRowsAsync(long after)
    {
        Before = null;
        await LoadAsync(after);
        return Partial("_LogRows", this);
    }

    public Task OnGetAsync() => LoadAsync(null);

    private async Task LoadAsync(long? after)
    {
        var q = db.PromptLogs.AsNoTracking();
        if (Stage != null) q = q.Where(l => l.StageId == Stage);
        if (Purpose != null) q = q.Where(l => l.Purpose == Purpose);
        if (Errors) q = q.Where(l => l.Error != null);
        if (LeaksOnly) q = q.Where(l => l.Leaks != "");
        if (Before != null) q = q.Where(l => l.Id < Before);
        if (after != null) q = q.Where(l => l.Id > after);
        Items = await q.OrderByDescending(l => l.Id).Take(PageSize).ToListAsync();
        RoleNames = await db.Roles.ToDictionaryAsync(r => r.Id, r => r.Name);
    }
}
