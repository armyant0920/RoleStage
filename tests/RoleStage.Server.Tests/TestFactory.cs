using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Tests;

/// <summary>
/// 假的 AI：依提示內容決定回覆，並記下所有送出的提示。
/// 預設回覆：不發言。
/// </summary>
public sealed class FakeAi : IAiBackend
{
    public AiProviderKind Kind => AiProviderKind.OpenAiCompatible;
    public ConcurrentQueue<string> Prompts { get; } = new();
    /// <summary>每次呼叫的 effort（精簡思考時是 low）。</summary>
    public ConcurrentQueue<string?> Efforts { get; } = new();
    public Func<string, string>? Respond { get; set; }
    /// <summary>每次呼叫等待（模擬思考時間）。</summary>
    public int DelayMs { get; set; }

    /// <summary>每次呼叫隨附的圖（提示、圖片數）。</summary>
    public ConcurrentQueue<(string Prompt, int Images)> Calls { get; } = new();
    /// <summary>為 true 時，帶圖的呼叫回 400（模擬不接受圖片的來源）。</summary>
    public bool RejectImages { get; set; }

    public Task<(string, int?, int?)> CompleteAsync(AiProvider p, string? apiKey, string model, AiCall call, CancellationToken ct)
    {
        Efforts.Enqueue(call.Effort);
        Calls.Enqueue((call.Prompt, call.Images?.Count ?? 0));
        if (RejectImages && call.Images is { Count: > 0 }) throw new AiException("error", "AI 來源回應錯誤（400）：image input is not supported") { Status = 400 };
        return CompleteAsync(p, apiKey, model, call.Prompt, ct);
    }

    public async Task<(string, int?, int?)> CompleteAsync(AiProvider p, string? apiKey, string model, string prompt, CancellationToken ct)
    {
        Prompts.Enqueue(prompt);
        if (DelayMs > 0) await Task.Delay(DelayMs, ct);
        var r = Respond?.Invoke(prompt) ?? Silent();
        if (r == "!rate") throw new AiException("rate_limited", "測試：使用量限制");
        if (r == "!down") throw new AiException("unavailable", "測試：連不上");
        return (r, 10, 5);
    }

    /// <summary>提示是不是給某個角色的。</summary>
    public static bool For(string prompt, string name) => prompt.Contains("名字：" + name + "\n", StringComparison.Ordinal);

    public static bool IsJudge(string prompt) => prompt.StartsWith("你是一場模擬對話的中立觀察者", StringComparison.Ordinal);

    public static string Silent(string thought = "") => Reply([], urgency: 0, thought: thought);

    public static string Reply(string[] messages, int urgency = 6, string thought = "", string expectReply = "大家", bool finished = true,
        string addressedTo = "大家", string yieldTo = "", object? selfCheck = null, bool wrapUp = false)
        => JsonSerializer.Serialize(new { addressedTo, finished, thought, selfCheck, yieldTo, urgency, messages, expectReply, wrapUp });
}

/// <summary>
/// 測試用的伺服器：真的 SQL Server（每個測試類別一個資料庫）、假的 AI、關掉停頓。
/// 資料庫位置用環境變數 ROLESTAGE_TEST_DB 指定；Windows 預設 LocalDB，其他平台預設 localhost:14334。
/// </summary>
public sealed class TestFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public FakeAi Ai { get; } = new();
    public string ConnectionString { get; }
    private readonly string _dbName = "RoleStageTest_" + Guid.NewGuid().ToString("N")[..10];

    public TestFactory()
    {
        var b = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ROLESTAGE_TEST_DB")
            ?? (OperatingSystem.IsWindows()
                ? "Server=(localdb)\\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=True"
                : "Server=localhost,14334;User Id=sa;Password=RoleStage_Dev_Passw0rd!;TrustServerCertificate=True"))
        { InitialCatalog = _dbName };
        ConnectionString = b.ConnectionString;
    }

    /// <summary>假的 ChatNow（ChatNow 接頭的測試用）。</summary>
    public FakeChatNow ChatNow { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = ConnectionString,
            ["Engine:Pacing"] = "false",
            ["Engine:PresenceSeconds"] = "0",
            ["Engine:AutoMemorySeconds"] = "0",
            ["Engine:RelayLearnMinutes"] = "0",
            ["Engine:SocialScheduleSeconds"] = "0",
            ["Engine:MaintenanceMinutes"] = "0",
        }));
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<IAiBackend>();
            s.AddSingleton<IAiBackend>(Ai);
            s.AddHttpClient("chatnow").ConfigurePrimaryHttpMessageHandler(() => ChatNow.Handler());
        });
    }

    public async Task InitializeAsync()
    {
        var cfg = Services.GetRequiredService<DatabaseConfig>();
        await cfg.MigrateAsync(Services, default);
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var u = new AdminUser { UserName = "admin", NormalizedUserName = "ADMIN", CreatedAt = DateTime.UtcNow };
        u.PasswordHash = new Microsoft.AspNetCore.Identity.PasswordHasher<AdminUser>().HashPassword(u, "admin-password");
        db.AdminUsers.Add(u);
        db.AiProviders.Add(new AiProvider { Name = "假的", Kind = AiProviderKind.OpenAiCompatible, Endpoint = "http://fake", ModelDefault = "fake", IsDefault = true, CreatedAt = DateTime.UtcNow, MaxConcurrency = 8 });
        await db.SaveChangesAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        await using var conn = new SqlConnection(master);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF DB_ID('{_dbName}') IS NOT NULL BEGIN ALTER DATABASE [{_dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_dbName}]; END";
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> DbAsync<T>(Func<RoleStageDb, Task<T>> f)
    {
        using var scope = Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<RoleStageDb>());
    }

    public async Task<Role> AddRoleAsync(string name, string persona = "", string style = "", string memory = "", string skills = "", string[]? aliases = null)
        => await DbAsync(async db =>
        {
            var r = new Role
            {
                Key = "k" + Guid.NewGuid().ToString("N")[..8], Name = name, NormalizedName = name.ToUpperInvariant(), Persona = persona, Style = style,
                Memory = memory, Skills = skills, Aliases = string.Join("\n", aliases ?? []), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            db.Roles.Add(r);
            await db.SaveChangesAsync();
            return r;
        });

    /// <summary>建立用戶端並傳回帶金鑰的 HttpClient。</summary>
    public async Task<HttpClient> ClientAsync(string name = "測試用戶端", bool hostAccess = false)
    {
        var key = Secrets.NewClientKey();
        await DbAsync(async db =>
        {
            db.ApiClients.Add(new ApiClient { Name = name, KeyHash = Secrets.HashKey(key), KeyHint = "…" + key[^4..], HostAccess = hostAccess, CreatedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        var c = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return c;
    }

    /// <summary>等到條件成立（引擎在背景執行）。</summary>
    public static async Task Until(Func<Task<bool>> cond, int timeoutMs = 15000, string what = "條件")
    {
        var t0 = DateTime.UtcNow;
        while (!await cond())
        {
            if ((DateTime.UtcNow - t0).TotalMilliseconds > timeoutMs) throw new TimeoutException("等不到" + what);
            await Task.Delay(50);
        }
    }

    /// <summary>等到這場閒下來（沒有在輪流、思考或判定）。</summary>
    public async Task IdleAsync(int stageId, int timeoutMs = 15000)
    {
        var engine = Services.GetRequiredService<Engine.StageEngine>();
        await Task.Delay(100);
        await Until(() =>
        {
            var st = engine.State(stageId);
            lock (st.Sync) return Task.FromResult(!st.Busy && st.Thinking.Count == 0 && !st.Judging && !st.Recapping);
        }, timeoutMs, "引擎閒下來");
        await Task.Delay(100);
        var st2 = engine.State(stageId);
        await Until(() => { lock (st2.Sync) return Task.FromResult(!st2.Busy && !st2.Judging); }, timeoutMs, "引擎閒下來");
    }
}

public static class HttpExt
{
    public static async Task<JsonNode> Json(this HttpResponseMessage r)
    {
        var s = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode && r.StatusCode != System.Net.HttpStatusCode.Accepted && r.StatusCode != System.Net.HttpStatusCode.Created)
            throw new HttpRequestException($"HTTP {(int)r.StatusCode}: {s}");
        return JsonNode.Parse(s)!;
    }

    public static async Task<JsonNode> PostJson(this HttpClient c, string url, object body) => await (await c.PostAsJsonAsync(url, body)).Json();
    public static async Task<JsonNode> GetJson(this HttpClient c, string url) => await (await c.GetAsync(url)).Json();
}
