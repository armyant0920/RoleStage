using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.SqlServer;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Platforms;
using RoleStage.Server.Social;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Data;

/// <summary>資料管理：資料庫用了多少空間（各資料表）、警示門檻、各種資料保留多久、社群平台存哪些帳號的圖片、備份到指定的資料夾。</summary>
public class IndexModel(RoleStageDb db, DataMaintenance maint, AppSettingsStore settings, SocialService social) : PageModel
{
    public DatabaseSize? Size;
    public string? SizeError;
    public string? Warning;
    public int WarnMb;
    public Dictionary<string, int> Retention = [];
    public List<(PlatformInfo Info, string Scope, int Count, long Bytes)> Media = [];
    public string Folder = "";
    public bool Daily, Keys = true;
    public int Keep;
    public DateTime? LastBackup;
    public string? LastPath, LastError;
    public List<FileInfo> Files = [];

    /// <summary>資料表的中文名稱（看得懂哪一種資料占空間）。</summary>
    public static string TableName(string t) => t switch
    {
        "StageMessages" => "場次的訊息（含 Team+ 存下的訊息）", "StageImages" => "圖片（Team+ 的相片、場次的附圖）", "PromptLogs" => "送出紀錄（每次 AI 呼叫的完整提示與回覆）",
        "SocialPosts" => "社群貼文", "SocialMedia" => "社群貼文的圖片與影片封面", "SocialAccounts" => "社群帳號", "SocialNotices" => "社群動態",
        "SocialDrafts" => "社群的預演與草稿", "SocialTrends" => "趨勢分析", "Thoughts" => "內心獨白", "SelfChecks" => "自評", "Roles" => "角色", "RoleVersions" => "角色的舊版本",
        "Stages" => "場次", "StageDocuments" => "場次的資料", "StageReports" => "觀察報告", "RelayConversations" => "Team+ 的對話", "RelaySuggestions" => "學習建議",
        _ => t,
    };

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        try { Size = await maint.SizeAsync(ct); } catch (Exception e) { SizeError = e.Message; }
        Warning = await maint.WarningAsync(ct);
        WarnMb = await maint.WarnMbAsync(ct);
        Retention = await maint.RetentionAsync(ct);
        foreach (var p in PlatformCatalog.All.Where(p => p.Kind == PlatformKind.Social && p.Available))
        {
            var s = await db.SocialMedia.AsNoTracking().Where(m => m.Platform == p.Key).GroupBy(m => 1).Select(g => new { N = g.Count(), B = g.Sum(m => (long)m.Bytes) }).FirstOrDefaultAsync(ct);
            Media.Add((p, await social.MediaScopeAsync(p.Key, ct), s?.N ?? 0, s?.B ?? 0));
        }
        Folder = await maint.FolderAsync(ct);
        Daily = await settings.GetAsync(SettingKeys.BackupDaily, ct) == "true";
        Keys = await settings.GetAsync(SettingKeys.BackupKeys, ct) != "false";
        Keep = await settings.IntAsync(SettingKeys.BackupKeep, DataMaintenance.DefaultKeep, ct);
        if ((await settings.GetAsync(SettingKeys.BackupLast, ct))?.Split('|', 2) is [var at, var path])
        {
            LastBackup = DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            LastPath = path;
        }
        if ((await settings.GetAsync(SettingKeys.BackupLastError, ct))?.Split('|', 2) is [_, var err] && err.Length > 0) LastError = err;
        Files = DataMaintenance.Backups(Folder);
    }

    public async Task<IActionResult> OnPostWarnAsync(int warnMb)
    {
        await settings.SetAsync(SettingKeys.WarnMb, Math.Clamp(warnMb, 1, 1_000_000).ToString());
        TempData["Flash"] = "已儲存警示門檻";
        return Redirect("/data");
    }

    public async Task<IActionResult> OnPostRetentionAsync(Dictionary<string, int> days, string? act)
    {
        foreach (var i in DataMaintenance.Items)
            if (days.TryGetValue(i.Key, out var d)) await settings.SetAsync(SettingKeys.Retention(i.Key), Math.Clamp(d, 0, 36500).ToString());
        if (act == "clean")
        {
            var r = await maint.CleanAsync(HttpContext.RequestAborted);
            var done = r.Where(x => x.Deleted > 0).Select(x => x.Name + " " + x.Deleted + " 筆").ToList();
            TempData["Flash"] = "已儲存並清理：" + (done.Count > 0 ? string.Join("；", done) : "沒有過期的資料");
        }
        else TempData["Flash"] = "已儲存保留期限（背景每小時清理一次）";
        return Redirect("/data");
    }

    public async Task<IActionResult> OnPostMediaAsync(string platform, string scope)
    {
        if (PlatformCatalog.Get(platform) is not { Kind: PlatformKind.Social } p) return Redirect("/data");
        await settings.SetAsync(SettingKeys.MediaScope(p.Key), scope is "none" or "all" ? scope : "tracked");
        TempData["Flash"] = "已儲存 " + p.Name + " 的圖片設定";
        return Redirect("/data#media");
    }

    public async Task<IActionResult> OnPostBackupAsync(string? folder, bool daily, int keep, bool keys, string? act)
    {
        await settings.SetAsync(SettingKeys.BackupFolder, (folder ?? "").Trim());
        await settings.SetAsync(SettingKeys.BackupDaily, daily ? "true" : "false");
        await settings.SetAsync(SettingKeys.BackupKeep, Math.Clamp(keep, 1, 365).ToString());
        await settings.SetAsync(SettingKeys.BackupKeys, keys ? "true" : "false");
        if (act == "now")
        {
            try { TempData["Flash"] = "備份好了：" + await maint.BackupAsync(HttpContext.RequestAborted); }
            catch (StageException e) { TempData["FlashErr"] = e.Message; }
        }
        else TempData["Flash"] = daily ? "已儲存：每天自動備份一次，保留最近 " + Math.Clamp(keep, 1, 365) + " 份" : "已儲存備份設定";
        return Redirect("/data#backup");
    }
}
