using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

public class EditModel(RoleStageDb db, RoleLibrary lib, TagService tags, TimeProvider time) : PageModel
{
    /// <summary>別名與新標籤的分隔字元。用 char[] 而不是集合運算式：.NET 8 SDK 的編譯器會把 [',', …] 當成 Split(string) 與 Split(char[]) 都可以，判定模稜兩可。</summary>
    private static readonly char[] Separators = [',', '，', '、', '\n'];

    [BindProperty] public Role Role { get; set; } = new();
    [BindProperty] public string? AliasText { get; set; }
    /// <summary>勾選的標籤。</summary>
    [BindProperty] public List<int> TagIds { get; set; } = [];
    /// <summary>順便新增的標籤（逗號或頓號分隔）。</summary>
    [BindProperty] public string? NewTags { get; set; }
    /// <summary>各平台習慣：平台代號 → 文字。</summary>
    [BindProperty] public Dictionary<string, string?> Habits { get; set; } = [];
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
            Habits = await db.RolePlatformHabits.Where(x => x.RoleId == r.Id).ToDictionaryAsync(x => x.Platform, x => (string?)x.Text);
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
        r.AutoMemory = Role.AutoMemory;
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
            await SaveHabitsAsync(r.Id, ct);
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

    /// <summary>各平台習慣：有字的新增或更新，清空的刪掉；只收平台登記表裡的平台。</summary>
    private async Task SaveHabitsAsync(int roleId, CancellationToken ct)
    {
        var existing = await db.RolePlatformHabits.Where(x => x.RoleId == roleId).ToListAsync(ct);
        foreach (var p in RoleStage.Server.Platforms.PlatformCatalog.All)
        {
            var text = RoleStage.Server.Engine.TextUtil.Clip((Habits.GetValueOrDefault(p.Key) ?? "").Trim(), RolePlatformHabit.MaxLength);
            var row = existing.FirstOrDefault(x => x.Platform == p.Key);
            if (text.Length == 0) { if (row != null) db.RolePlatformHabits.Remove(row); continue; }
            if (row == null) db.RolePlatformHabits.Add(row = new RolePlatformHabit { RoleId = roleId, Platform = p.Key });
            if (row.Text != text) { row.Text = text; row.UpdatedAt = time.GetUtcNow().UtcDateTime; }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>還原到某一版（目前的內容先存成一版）。</summary>
    /// <summary>
    /// 這個角色（已儲存的內容）的角色包（multi-role-chat-roles v1，和角色庫的匯出相同，成品也能匯入）。
    /// copy=true 時直接回 JSON 文字給「複製設定」，否則下載檔案。
    /// </summary>
    public async Task<IActionResult> OnGetExportAsync(int id, bool memory, bool copy)
    {
        var r = await db.Roles.AsNoTracking().Include(x => x.Tags).FirstOrDefaultAsync(x => x.Id == id);
        if (r == null) return NotFound();
        var names = await db.Tags.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name);
        var json = RoleLibrary.Export([r], memory, time.GetUtcNow().UtcDateTime, x => x.Tags.Select(t => names.GetValueOrDefault(t.TagId, "")).Where(n => n.Length > 0).Order());
        if (copy) return Content(json, "application/json; charset=utf-8");
        var file = string.Concat(r.Name.Split(Path.GetInvalidFileNameChars())).Trim();
        return File(System.Text.Encoding.UTF8.GetBytes(json), "application/json", (file.Length > 0 ? file : "role") + ".json");
    }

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
