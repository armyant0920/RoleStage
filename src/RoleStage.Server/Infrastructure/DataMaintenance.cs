using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Data.SqlServer;
using RoleStage.Server.Engine;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Infrastructure;

/// <summary>一種可以設定保留多久的資料。DefaultDays：0 表示永久。</summary>
public sealed record RetentionItem(string Key, string Name, int DefaultDays, string Note);

/// <summary>
/// 資料管理：各種資料保留多久（使用者在「資料管理」頁設定，背景每小時清一次）、資料庫的大小與警示、備份到指定的資料夾（可以每天自動）。
/// </summary>
public sealed class DataMaintenance(RoleStageDb db, AppSettingsStore settings, EngineOptions opt, IConfiguration config, IWebHostEnvironment env, TimeProvider time)
{
    public static readonly IReadOnlyList<RetentionItem> Items =
    [
        new("social-posts", "社群貼文：沒追蹤、不是你、也沒對應角色的帳號", 60, "從最後一次在畫面上看到算起"),
        new("social-tracked-posts", "社群貼文：追蹤的、你自己的、對應到角色的帳號", 0, "從貼文的時間算起"),
        new("social-media", "社群貼文的圖片與影片封面", 0, "從存下的時間算起；貼文刪掉時它的圖片一起刪"),
        new("social-notices", "社群動態（通知）", 60, "從看到的時間算起"),
        new("logs", "送出紀錄：不屬於任何場次的（趨勢分析、預演與寫貼文、學習的分析、測試連線）", 0, "場次的送出紀錄跟著場次刪除，不在這裡"),
    ];

    /// <summary>預設的警示門檻（MB）：Express／LocalDB 上限 10 GB 的八成。</summary>
    public const int DefaultWarnMb = 8192;
    public const int DefaultKeep = 7;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<Dictionary<string, int>> RetentionAsync(CancellationToken ct = default)
    {
        var r = new Dictionary<string, int>();
        foreach (var i in Items) r[i.Key] = Math.Max(0, await settings.IntAsync(SettingKeys.Retention(i.Key), i.DefaultDays, ct));
        return r;
    }

    /// <summary>依保留天數清掉過期的資料（0 表示永久）；沒有貼文的圖片一律清掉。傳回每一種刪了幾筆。</summary>
    public async Task<List<(string Name, int Deleted)>> CleanAsync(CancellationToken ct = default)
    {
        var days = await RetentionAsync(ct);
        var now = Now;
        var keep = db.SocialAccounts.Where(a => a.Tracked || a.IsMe || a.RoleId != null);
        var result = new List<(string, int)>();
        string Name(string key) => Items.First(i => i.Key == key).Name;
        if (days["social-posts"] is > 0 and var d1)
        {
            var before = now.AddDays(-d1);
            result.Add((Name("social-posts"), await db.SocialPosts.Where(p => p.LastSeenAt < before
                && !keep.Any(a => a.ClientId == p.ClientId && a.Platform == p.Platform && a.HandleNorm == p.AuthorNorm)).ExecuteDeleteAsync(ct)));
        }
        if (days["social-tracked-posts"] is > 0 and var d2)
        {
            var before = now.AddDays(-d2);
            result.Add((Name("social-tracked-posts"), await db.SocialPosts.Where(p => (p.PostedAt ?? p.FirstSeenAt) < before
                && keep.Any(a => a.ClientId == p.ClientId && a.Platform == p.Platform && a.HandleNorm == p.AuthorNorm)).ExecuteDeleteAsync(ct)));
        }
        var media = 0;
        if (days["social-media"] is > 0 and var d3)
        {
            var before = now.AddDays(-d3);
            media += await db.SocialMedia.Where(m => m.CreatedAt < before).ExecuteDeleteAsync(ct);
        }
        media += await db.SocialMedia.Where(m => !db.SocialPosts.Any(p => p.ClientId == m.ClientId && p.Platform == m.Platform && p.Code == m.PostCode)).ExecuteDeleteAsync(ct);
        result.Add((Name("social-media"), media));
        if (days["social-notices"] is > 0 and var d4)
        {
            var before = now.AddDays(-d4);
            result.Add((Name("social-notices"), await db.SocialNotices.Where(n => n.SeenAt < before).ExecuteDeleteAsync(ct)));
        }
        if (days["logs"] is > 0 and var d5)
        {
            var before = now.AddDays(-d5);
            result.Add((Name("logs"), await db.PromptLogs.Where(l => l.StageId == null && l.CreatedAt < before).ExecuteDeleteAsync(ct)));
        }
        return result;
    }

    public Task<DatabaseSize> SizeAsync(CancellationToken ct = default) => SqlServerMaintenance.SizeAsync(db, ct);

    public async Task<int> WarnMbAsync(CancellationToken ct = default) => Math.Max(1, await settings.IntAsync(SettingKeys.WarnMb, DefaultWarnMb, ct));

    /// <summary>超過警示門檻或接近 Express 的上限時的提醒；沒有就是 null。</summary>
    public async Task<string?> WarningAsync(CancellationToken ct = default)
    {
        DatabaseSize size;
        try { size = await SizeAsync(ct); } catch (Exception) { return null; }
        var warn = await WarnMbAsync(ct) * 1024L * 1024;
        if (size.Express && size.DataFileBytes > DatabaseSize.ExpressLimit * 0.9)
            return "資料庫的資料檔已經 " + Mb(size.DataFileBytes) + "，接近 SQL Server Express／LocalDB 的 10 GB 上限：請到「資料管理」縮短保留期限、清理或備份後刪除舊資料。";
        if (size.UsedBytes > warn)
            return "資料庫已經用了 " + Mb(size.UsedBytes) + "，超過你設定的警示門檻 " + Mb(warn) + "：可以到「資料管理」看看是哪些資料、調整保留期限。";
        return null;
    }

    public static string Mb(double bytes) => bytes < 1024 * 1024 ? (bytes / 1024).ToString("0") + " KB"
        : bytes < 1024.0 * 1024 * 1024 ? (bytes / 1024 / 1024).ToString("0.0") + " MB" : (bytes / 1024 / 1024 / 1024).ToString("0.00") + " GB";

    // ---------------------------------------------------------------- 備份

    /// <summary>預設的備份資料夾：Windows 是「文件\RoleStage 備份」；其他系統要自己填（SQL Server 在另一台機器或容器裡時，路徑是那台的）。</summary>
    public static string DefaultFolder => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RoleStage 備份") : "";

    public async Task<string> FolderAsync(CancellationToken ct = default)
        => (await settings.GetAsync(SettingKeys.BackupFolder, ct)) is { Length: > 0 } f ? f : DefaultFolder;

    /// <summary>加密金鑰的資料夾（AI 金鑰等加密內容要靠它解開；換電腦還原時要一起搬）。</summary>
    public string KeysFolder => KeyStore.Resolve(config["DataProtection:KeysPath"], env.ContentRootPath);

    /// <summary>
    /// 備份一次：資料庫的完整備份（.bak）寫到資料夾，設定要的話把加密金鑰複製到資料夾裡的 keys；只留最近幾份。
    /// 傳回備份檔的完整路徑。失敗時記下原因再丟出。
    /// </summary>
    public async Task<string> BackupAsync(CancellationToken ct = default)
    {
        var folder = (await FolderAsync(ct)).Trim();
        try
        {
            if (folder.Length == 0) throw new StageException(400, "no_folder", "還沒有設定備份資料夾");
            if (!Path.IsPathFullyQualified(folder)) throw new StageException(400, "bad_folder", "備份資料夾要寫完整的路徑（例如 D:\\RoleStage 備份）");
            try { Directory.CreateDirectory(folder); } catch (Exception) { /* SQL Server 在別的機器上：資料夾要在那台建好 */ }
            var local = TimeZoneInfo.ConvertTimeFromUtc(Now, ReplyHours.Zone(opt.TimeZone));
            var path = Path.Combine(folder, "RoleStage-" + local.ToString("yyyyMMdd-HHmmss") + ".bak");
            try { await SqlServerMaintenance.BackupAsync(db, path, ct); }
            catch (Microsoft.Data.SqlClient.SqlException e)
            {
                throw new StageException(500, "backup_failed", "備份失敗：" + e.Message + "（資料夾要在 SQL Server 那台電腦上、而且 SQL Server 有權限寫入）");
            }
            if (await settings.GetAsync(SettingKeys.BackupKeys, ct) != "false" && Directory.Exists(KeysFolder) && Directory.Exists(folder))
            {
                var dest = Path.Combine(folder, "keys");
                Directory.CreateDirectory(dest);
                foreach (var f in Directory.GetFiles(KeysFolder, "*.xml")) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
            }
            var keep = Math.Clamp(await settings.IntAsync(SettingKeys.BackupKeep, DefaultKeep, ct), 1, 365);
            foreach (var old in Backups(folder).Skip(keep)) { try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            await settings.SetAsync(SettingKeys.BackupLast, Now.ToString("o") + "|" + path, ct);
            await settings.SetAsync(SettingKeys.BackupLastError, "", ct);
            return path;
        }
        catch (StageException e)
        {
            await settings.SetAsync(SettingKeys.BackupLastError, Now.ToString("o") + "|" + e.Message, ct);
            throw;
        }
    }

    /// <summary>資料夾裡的備份檔（新的在前）；看不到資料夾時是空的。</summary>
    public static List<FileInfo> Backups(string folder)
    {
        try { return Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles("RoleStage-*.bak").OrderByDescending(f => f.Name, StringComparer.Ordinal).ToList() : []; }
        catch (Exception) { return []; }
    }

    /// <summary>每天自動備份：開著、而且上次成功備份超過 24 小時。</summary>
    public async Task<bool> DailyDueAsync(CancellationToken ct = default)
    {
        if (await settings.GetAsync(SettingKeys.BackupDaily, ct) != "true") return false;
        var last = (await settings.GetAsync(SettingKeys.BackupLast, ct))?.Split('|')[0];
        if (!DateTime.TryParse(last, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)) return true;
        var lastErr = (await settings.GetAsync(SettingKeys.BackupLastError, ct))?.Split('|')[0];
        // 失敗後隔一小時再試，不要每次檢查都試
        if (DateTime.TryParse(lastErr, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var e) && (Now - e).TotalHours < 1) return false;
        return (Now - t).TotalHours >= 24;
    }
}

/// <summary>背景維護：每隔 Engine:MaintenanceMinutes 分鐘（預設 60，0 表示不做）依保留期限清理，並在需要時做每天的自動備份。</summary>
public sealed class DataMaintenanceWorker(IServiceScopeFactory scopes, EngineOptions opt, TimeProvider time, ILogger<DataMaintenanceWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (opt.MaintenanceMinutes <= 0) return;
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(opt.MaintenanceMinutes), time, stop); }
            catch (OperationCanceledException) { break; }
            try
            {
                using var scope = scopes.CreateScope();
                var m = scope.ServiceProvider.GetRequiredService<DataMaintenance>();
                foreach (var (name, n) in await m.CleanAsync(stop)) if (n > 0) log.LogInformation("依保留期限刪除 {Name} {N} 筆", name, n);
                if (await m.DailyDueAsync(stop)) log.LogInformation("自動備份到 {Path}", await m.BackupAsync(stop));
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogWarning(e, "資料維護失敗"); }
        }
    }
}
