using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.SqlServer;

namespace RoleStage.Server.Infrastructure;

/// <summary>
/// 資料庫連線字串。存在設定檔（appsettings.json、環境變數或精靈寫的 appsettings.Local.json），不存在資料庫裡，
/// 否則初次設定時沒有地方存。精靈設定後立即生效，不必重新啟動。
/// </summary>
public sealed class DatabaseConfig(IConfiguration config, IWebHostEnvironment env, ILogger<DatabaseConfig> log)
{
    public const string LocalFileName = "appsettings.Local.json";
    private string? _override;
    private readonly SemaphoreSlim _migrate = new(1, 1);
    private volatile bool _ready;

    public string? ConnectionString
    {
        get
        {
            var cs = _override ?? config.GetConnectionString("Default");
            return string.IsNullOrWhiteSpace(cs) ? null : cs;
        }
    }

    public bool IsConfigured => ConnectionString != null;

    /// <summary>資料庫已建立並完成遷移。</summary>
    public bool IsReady => _ready;

    /// <summary>最近一次連線或建立資料表失敗的原因（成功後清掉）。</summary>
    public string? LastError { get; private set; }
    private DateTime _failedAt;

    /// <summary>
    /// 確保資料庫可以用：已就緒直接回 true；啟動時的遷移還在進行（例如 LocalDB 剛開機要等幾秒）就等它完成；
    /// 之前失敗過就再試一次（同一個失敗 10 秒內不重試）。
    /// </summary>
    public async Task<bool> EnsureReadyAsync(IServiceProvider services, CancellationToken ct)
    {
        if (_ready) return true;
        if (!IsConfigured) return false;
        if (LastError != null && DateTime.UtcNow - _failedAt < TimeSpan.FromSeconds(10)) return false;
        try
        {
            await MigrateAsync(services, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
        }
        return _ready;
    }

    public string LocalFilePath => Path.Combine(env.ContentRootPath, LocalFileName);

    /// <summary>測試能否連線。成功傳回 null，失敗傳回可以顯示的原因。</summary>
    public static async Task<string?> TestAsync(string connectionString, CancellationToken ct)
    {
        try
        {
            var b = new SqlConnectionStringBuilder(connectionString);
            var db = b.InitialCatalog;
            // 資料庫可能還不存在：先連 master 確認伺服器與帳號
            b.InitialCatalog = "master";
            b.ConnectTimeout = Math.Min(b.ConnectTimeout, 15);
            await using var conn = new SqlConnection(b.ConnectionString);
            await conn.OpenAsync(ct);
            return string.IsNullOrWhiteSpace(db) ? "連線字串沒有指定資料庫（Database=…）" : null;
        }
        catch (ArgumentException e)
        {
            return "連線字串格式不正確：" + e.Message;
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        {
            return "連不上資料庫：" + e.Message;
        }
    }

    /// <summary>寫入 appsettings.Local.json 並立即生效。</summary>
    public async Task SaveAsync(string connectionString, CancellationToken ct)
    {
        JsonObject root;
        try
        {
            root = File.Exists(LocalFilePath)
                ? JsonNode.Parse(await File.ReadAllTextAsync(LocalFilePath, ct)) as JsonObject ?? []
                : [];
        }
        catch (JsonException)
        {
            root = [];
        }
        if (root["ConnectionStrings"] is not JsonObject cs)
        {
            cs = [];
            root["ConnectionStrings"] = cs;
        }
        cs["Default"] = connectionString;
        await File.WriteAllTextAsync(LocalFilePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        _override = connectionString;
        _ready = false;
    }

    /// <summary>建立資料庫並套用遷移。</summary>
    public async Task MigrateAsync(IServiceProvider services, CancellationToken ct)
    {
        await _migrate.WaitAsync(ct);
        try
        {
            if (_ready) return;
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
            await db.Database.MigrateAsync(ct);
            _ready = true;
            LastError = null;
            log.LogInformation("資料庫已就緒");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LastError = e.Message;
            _failedAt = DateTime.UtcNow;
            throw;
        }
        finally
        {
            _migrate.Release();
        }
    }

    public void Configure(DbContextOptionsBuilder o)
    {
        var cs = ConnectionString ?? throw new InvalidOperationException("尚未設定資料庫");
        o.UseRoleStageSqlServer(cs);
    }
}
