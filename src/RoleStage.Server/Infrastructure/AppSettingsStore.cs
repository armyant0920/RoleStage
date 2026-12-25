using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Infrastructure;

/// <summary>存在 AppSettings 的設定（資料管理、社群平台的圖片範圍等）。值都是文字，400 字以內。</summary>
public sealed class AppSettingsStore(RoleStageDb db)
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
        => await db.AppSettings.AsNoTracking().Where(x => x.Key == key).Select(x => x.Value).FirstOrDefaultAsync(ct);

    public async Task<int> IntAsync(string key, int fallback, CancellationToken ct = default)
        => int.TryParse(await GetAsync(key, ct), out var v) ? v : fallback;

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        var s = await db.AppSettings.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (s == null) db.AppSettings.Add(s = new AppSetting { Key = key });
        s.Value = value.Length > 400 ? value[..400] : value;
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>設定的名稱。</summary>
public static class SettingKeys
{
    /// <summary>社群平台存哪些帳號的圖片：none、tracked（追蹤的與自己的，預設）、all。</summary>
    public static string MediaScope(string platform) => "social:media:" + platform;
    /// <summary>保留天數（0 表示永久）：見 DataRetention.Items。</summary>
    public static string Retention(string item) => "retention:" + item;
    public const string WarnMb = "data:warn-mb";
    public const string BackupFolder = "backup:folder";
    public const string BackupDaily = "backup:daily";
    public const string BackupKeep = "backup:keep";
    public const string BackupKeys = "backup:keys";
    public const string BackupLast = "backup:last";
    public const string BackupLastError = "backup:last-error";
}
