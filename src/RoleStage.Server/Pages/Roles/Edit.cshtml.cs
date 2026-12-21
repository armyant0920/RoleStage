using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

public class EditModel(RoleStageDb db, RoleLibrary lib, TagService tags) : PageModel
{
    /// <summary>別名與新標籤的分隔字元。用 char[] 而不是集合運算式：.NET 8 SDK 的編譯器會把 [',', …] 當成 Split(string) 與 Split(char[]) 都可以，判定模稜兩可。</summary>
    private static readonly char[] Separators = [',', '，', '、', '\n'];

    [BindProperty] public Role Role { get; set; } = new();
    [BindProperty] public string? AliasText { get; set; }
    /// <summary>勾選的標籤。</summary>
    [BindProperty] public List<int> TagIds { get; set; } = [];
    /// <summary>順便新增的標籤（逗號或頓號分隔）。</summary>
    [BindProperty] public string? NewTags { get; set; }
    public string? Error;
    public List<RoleVersion> Versions = [];
    public List<TagInfo> AllTags = [];
    public (int All, int Open) Stages;

    private async Task LoadExtrasAsync(int roleId)
    {
        AllTags = await tags.ListAsync(HttpContext.RequestAborted);
        if (roleId != 0) Stages = (await lib.StageCountsAsync(HttpContext.RequestAborted)).GetValueOrDefault(roleId);
    }

    public async Task<IActionResult> OnGetAsync(int? id)
    {
        if (id != null)
        {
            var r = await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound();
            Role = r;
            Versions = await db.RoleVersions.Where(v => v.RoleId == r.Id).OrderByDescending(v => v.Id).ToListAsync();
            TagIds = await db.RoleTags.Where(x => x.RoleId == r.Id).Select(x => x.TagId).ToListAsync();
        }
        else
        {
            Role.Color = RoleLibrary.Colors[await db.Roles.CountAsync() % RoleLibrary.Colors.Length];
        }
        await LoadExtrasAsync(Role.Id);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id)
    {
        var r = id == null ? new Role() : await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
        if (r == null) return NotFound();
        if (r.Id != 0 && RoleLibrary.VersionChanged(r, Role.Persona ?? "", Role.Skills ?? "", Role.Style ?? "", Role.Memory ?? ""))
            await lib.SnapshotAsync(r, "手動編輯前", HttpContext.RequestAborted);
        r.Name = Role.Name ?? "";
        r.Color = string.IsNullOrWhiteSpace(Role.Color) ? "#1673c9" : Role.Color.Trim();
        r.Tier = Role.Tier;
        r.MaxMessages = RoleStage.Server.Engine.Pacing.Max(Role.MaxMessages);
        r.Persona = Role.Persona ?? "";
        r.Skills = Role.Skills ?? "";
        r.Memory = Role.Memory ?? "";
        r.Style = Role.Style ?? "";
        r.Aliases = string.Join("\n", (AliasText ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        r.ReplyHours = (Role.ReplyHours ?? "").Trim();
        var ct = HttpContext.RequestAborted;
        try
        {
            if (r.ReplyHours.Length > RoleStage.Server.Engine.ReplyHours.MaxLength) throw new StageException(400, "reply_hours_invalid", "回覆時段最多 300 個字");
            RoleStage.Server.Engine.ReplyHours.Parse(r.ReplyHours, out var hoursError);
            if (hoursError != null) throw new StageException(400, "reply_hours_invalid", "回覆時段：" + hoursError);
            // 先處理新標籤（名稱重複或超過上限時，角色也不儲存，讓使用者改正）
            var skipped = new List<string>();
            var extra = await tags.EnsureByNamesAsync((NewTags ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), skipped, ct);
            if (skipped.Count > 0) throw new StageException(400, "tag_invalid", string.Join("；", skipped));
            await lib.SaveAsync(r, ct);
            await tags.SetRoleTagsAsync(r.Id, TagIds.Concat(extra), ct);
        }
        catch (StageException e)
        {
            Error = e.Message;
            Role = r;
            await LoadExtrasAsync(r.Id);
            return Page();
        }
        TempData["Flash"] = "已儲存 " + r.Name;
        return Redirect("/roles");
    }

    /// <summary>還原到某一版（目前的內容先存成一版）。</summary>
    public async Task<IActionResult> OnPostRestoreAsync(int? id, long versionId)
    {
        var r = await db.Roles.FirstOrDefaultAsync(x => x.Id == id);
        if (r == null) return NotFound();
        try
        {
            await lib.RestoreAsync(r, versionId, HttpContext.RequestAborted);
            TempData["Flash"] = "已還原 " + r.Name + "（還原前的內容也存成一版）";
        }
        catch (StageException e)
        {
            TempData["FlashErr"] = e.Message;
        }
        return Redirect("/roles/edit/" + r.Id);
    }

    /// <summary>刪除角色：已發過的訊息保留，私密內容一起刪掉（RoleLibrary.DeleteAsync）。</summary>
    public async Task<IActionResult> OnPostDeleteAsync(int? id)
    {
        if (id == null) return Redirect("/roles");
        var (names, stageIds) = await lib.DeleteAsync([id.Value], HttpContext.RequestAborted);
        if (names.Count > 0) TempData["Flash"] = "已刪除 " + names[0] + (stageIds.Count > 0 ? "，已從 " + stageIds.Count + " 個場次中移除，已發過的訊息保留" : "") + "。";
        return Redirect("/roles");
    }
}
