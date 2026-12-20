using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Tests;

internal static partial class Html
{
    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex Token();

    public static async Task<string> TokenAsync(HttpClient c, string url)
    {
        var html = await c.GetStringAsync(url);
        var m = Token().Match(html);
        Assert.True(m.Success, "頁面上沒有防偽權杖：" + url);
        return m.Groups[1].Value;
    }

    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient c, string pageUrl, string postUrl, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = await TokenAsync(c, pageUrl);
        return await c.PostAsync(postUrl, new FormUrlEncodedContent(form));
    }

    /// <summary>同一個欄位名稱可以出現多次（例如勾選多個場次）。</summary>
    public static async Task<HttpResponseMessage> PostFormListAsync(HttpClient c, string pageUrl, string postUrl, List<KeyValuePair<string, string>> form)
    {
        form.Add(new("__RequestVerificationToken", await TokenAsync(c, pageUrl)));
        return await c.PostAsync(postUrl, new FormUrlEncodedContent(form));
    }

    public static async Task<HttpResponseMessage> PostFileAsync(HttpClient c, string pageUrl, string postUrl, string field, string fileName, string content)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(await TokenAsync(c, pageUrl)), "__RequestVerificationToken" },
            { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(content)), field, fileName },
        };
        return await c.PostAsync(postUrl, form);
    }

    public static async Task LoginAsync(HttpClient c)
    {
        var r = await PostFormAsync(c, "/login", "/login", new() { ["UserName"] = "admin", ["Password"] = "admin-password" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
    }
}

/// <summary>管理頁、主持連結、角色包、驗證。</summary>
public class WebTests(TestFactory f) : IClassFixture<TestFactory>
{
    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task 沒登入不能進管理頁_API_要金鑰()
    {
        var b = Browser();
        foreach (var p in new[] { "/", "/roles", "/stages", "/providers", "/clients", "/logs", "/account" })
        {
            var r = await b.GetAsync(p);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.StartsWith("/login", r.Headers.Location!.PathAndQuery);
        }
        var api = await b.GetAsync("/api/roles");
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        Assert.Equal("unauthorized", (await api.Json2())["code"]!.GetValue<string>());
        var bad = Browser();
        bad.DefaultRequestHeaders.Authorization = new("Bearer", "rsk_wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await bad.GetAsync("/api/roles")).StatusCode);
    }

    [Fact]
    public async Task 管理員登入後每一頁都能打開()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var role = await f.AddRoleAsync("頁面測試角色");
        foreach (var p in new[] { "/", "/roles", "/roles/edit", "/roles/edit/" + role.Id, "/stages", "/stages/setup", "/roles/convert", "/providers", "/providers/edit", "/clients", "/logs", "/account", "/openapi/v1.json" })
        {
            var r = await b.GetAsync(p);
            Assert.True(r.StatusCode == HttpStatusCode.OK, p + " → " + (int)r.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Redirect, (await b.GetAsync("/setup")).StatusCode);
    }

    [Fact]
    public async Task 從管理頁建立試聊並在主持頁發言()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var role = await f.AddRoleAsync("試聊角色" + Guid.NewGuid().ToString("N")[..4]);
        var data = System.Text.Json.JsonSerializer.Serialize(new { name = "管理頁試聊", hostName = "老闆", roleIds = new[] { role.Id }, maxTurns = 8, quietSec = 4, thoughtsOn = true });
        var r = await Html.PostFormAsync(b, "/stages/setup", "/stages/setup", new() { ["Data"] = data, ["Act"] = "create" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var hostUrl = r.Headers.Location!.OriginalString;
        var id = int.Parse(hostUrl.Split('/').Last());
        var page = await b.GetAsync(hostUrl);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        // 主持頁的 JS 讀的是小寫開頭的欄位（角色庫、AI 來源下拉）
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("\"library\":[{\"id\":", html);
        Assert.Contains("\"providers\":[{\"id\":", html);

        f.Ai.Respond = p => FakeAi.Reply(["老闆好"], urgency: 6, expectReply: "老闆");
        var noHeader = await b.PostAsJsonAsync($"/api/stages/{id}/host/as-human", new { human = new { externalId = "host", name = "老闆" }, text = "大家好" });
        Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/stages/{id}/host/as-human") { Content = JsonContent.Create(new { human = new { externalId = "host", name = "老闆" }, text = "大家好" }) };
        req.Headers.Add("X-RoleStage", "1");
        Assert.Equal(HttpStatusCode.NoContent, (await b.SendAsync(req)).StatusCode);
        await f.IdleAsync(id);
        var view = await (await b.GetAsync($"/api/stages/{id}/host")).Json2();
        Assert.Contains(view["messages"]!.AsArray(), m => m!["text"]!.GetValue<string>() == "老闆好");
        Assert.Contains("老闆", PromptOf(role.Name));
        // 從資料庫讀回的時間也標成 UTC
        Assert.All(view["messages"]!.AsArray(), m => Assert.EndsWith("Z", m!["createdAt"]!.GetValue<string>()));
    }

    private string PromptOf(string name) => f.Ai.Prompts.Last(p => FakeAi.For(p, name));

    [Fact]
    public async Task 主持連結只開放那一場()
    {
        var role = await f.AddRoleAsync("連結角色" + Guid.NewGuid().ToString("N")[..4]);
        var c = await f.ClientAsync("ChatNow");
        var s1 = (await c.PostJson("/api/stages", new { name = "一", roleIds = new[] { role.Id } }))["id"]!.GetValue<int>();
        var s2 = (await c.PostJson("/api/stages", new { name = "二", roleIds = new[] { role.Id } }))["id"]!.GetValue<int>();
        var link = await c.PostJson($"/api/stages/{s1}/host-link", new { hostExternalId = "u7" });
        var url = new Uri(link["url"]!.GetValue<string>());

        var b = Browser();
        var r = await b.GetAsync(url.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/host/" + s1, r.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await b.GetAsync("/host/" + s1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await b.GetAsync($"/api/stages/{s1}/host")).StatusCode);
        // 別的場次、管理頁都進不去
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync("/host/" + s2)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/api/stages/{s2}/host")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await b.GetAsync("/roles")).StatusCode);
        Assert.Equal("u7", (await c.GetJson($"/api/stages/{s1}"))["hostExternalId"]!.GetValue<string>());
        // 竄改過的連結無效
        var bad = await Browser().GetAsync("/host-enter?t=" + Uri.EscapeDataString("x" + link["url"]!.GetValue<string>().Split("t=")[1]));
        Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        Assert.Contains("過期或無效", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task 角色包和成品互通()
    {
        // 成品匯出的格式（虛構內容）
        const string pack = """
        {"format":"multi-role-chat-roles","version":1,"exported":"2026/12/20 上午9:00:00","roles":[
         {"id":"mr8x1","name":"測試甲","color":"#ff2e7e","tier":"complex","aliases":["甲哥"],"persona":"人格甲","skills":"技能甲","style":"習慣甲","memory":"記憶甲"},
         {"id":"mr8x2","name":"測試乙","color":"#1673c9","tier":"default","aliases":[],"persona":"人格乙","skills":"","style":"","memory":""}]}
        """;
        using (var scope = f.Services.CreateScope())
        {
            var lib = scope.ServiceProvider.GetRequiredService<RoleLibrary>();
            var r = await lib.ImportAsync(pack, includeMemory: true, default);
            Assert.Equal(2, r.Added);
            var again = await lib.ImportAsync(pack.Replace("人格甲", "人格甲（改）"), includeMemory: false, default);
            Assert.Equal(2, again.Updated);
        }
        var roles = await f.DbAsync(db => db.Roles.Where(x => x.Key.StartsWith("mr8x")).OrderBy(x => x.Key).ToListAsync());
        Assert.Equal("人格甲（改）", roles[0].Persona);
        Assert.Equal("記憶甲", roles[0].Memory);
        Assert.Equal(["甲哥"], roles[0].AliasList().ToArray());
        Assert.Equal("complex", roles[0].Tier);

        var json = JsonNode.Parse(RoleLibrary.Export(roles, includeMemory: false, DateTime.UtcNow))!;
        Assert.Equal("multi-role-chat-roles", json["format"]!.GetValue<string>());
        Assert.Equal(1, json["version"]!.GetValue<int>());
        var a = json["roles"]![0]!;
        foreach (var k in new[] { "id", "name", "color", "tier", "aliases", "persona", "skills", "style", "memory" }) Assert.NotNull(a[k]);
        Assert.Equal("mr8x1", a["id"]!.GetValue<string>());
        Assert.Equal("", a["memory"]!.GetValue<string>());

        // 用戶端只拿到名字與顏色
        var c = await f.ClientAsync();
        var list = await (await c.GetAsync("/api/roles")).Content.ReadAsStringAsync();
        Assert.Contains("測試甲", list);
        Assert.DoesNotContain("人格甲", list);
        Assert.DoesNotContain("記憶甲", list);
    }

    [Fact]
    public async Task 停用的金鑰不能用()
    {
        var c = await f.ClientAsync("要停用的");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/roles")).StatusCode);
        await f.DbAsync(async db => { await db.ApiClients.Where(x => x.Name == "要停用的").ExecuteUpdateAsync(x => x.SetProperty(y => y.IsDisabled, true)); return 0; });
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/roles")).StatusCode);
    }

    [Fact]
    public async Task 驗證錯誤回傳_problem_json()
    {
        var c = await f.ClientAsync();
        var r = await c.PostAsJsonAsync("/api/stages", new { name = "x", maxTurns = 99 });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType!.MediaType);
        Assert.Equal("validation_failed", (await r.Json2())["code"]!.GetValue<string>());
        var nf = await c.GetAsync("/api/stages/999999");
        Assert.Equal(HttpStatusCode.NotFound, nf.StatusCode);
        Assert.Equal("stage_not_found", (await nf.Json2())["code"]!.GetValue<string>());
        var dup1 = await c.PostAsJsonAsync("/api/stages", new { name = "x", externalRef = "conv-1" });
        var dup2 = await c.PostAsJsonAsync("/api/stages", new { name = "x", externalRef = "conv-1" });
        Assert.Equal(HttpStatusCode.Created, dup1.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, dup2.StatusCode);
    }
}

/// <summary>初次設定精靈：沒有資料庫設定時，從頭走一遍。</summary>
public class SetupTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rs-setup-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TestFactory _db = new();
    private WebApplicationFactory<Program> _app = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseContentRoot(_root);
            b.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Default"] = "" }));
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        // 借用 TestFactory 的清理：刪掉精靈建立的資料庫
        await ((IAsyncLifetime)_db).DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task 精靈_資料庫_管理員_AI來源()
    {
        var b = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal("/setup", (await b.GetAsync("/")).Headers.Location!.OriginalString);
        var api = await b.GetAsync("/api/roles");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, api.StatusCode);
        Assert.Equal("setup_required", (await api.Json2())["code"]!.GetValue<string>());
        Assert.Contains("setup_required", await b.GetStringAsync("/health"));

        // 錯的連線字串
        var bad = await Html.PostFormAsync(b, "/setup", "/setup?handler=db", new() { ["ConnectionString"] = "Server=127.0.0.1,1;Database=x;User Id=sa;Password=x;TrustServerCertificate=True;Connect Timeout=2", ["Action"] = "test" });
        Assert.Contains("連不上資料庫", await bad.Content.ReadAsStringAsync());
        // 正確的
        var ok = await Html.PostFormAsync(b, "/setup", "/setup?handler=db", new() { ["ConnectionString"] = _db.ConnectionString, ["Action"] = "save" });
        Assert.Equal("/setup", ok.Headers.Location!.OriginalString);
        Assert.True(File.Exists(Path.Combine(_root, "appsettings.Local.json")));
        Assert.Contains(_db.ConnectionString.Split(';')[0], await File.ReadAllTextAsync(Path.Combine(_root, "appsettings.Local.json")));

        var short1 = await Html.PostFormAsync(b, "/setup", "/setup?handler=admin", new() { ["UserName"] = "boss", ["Password"] = "123", ["Confirm"] = "123" });
        Assert.Contains("至少 8 個字元", await short1.Content.ReadAsStringAsync());
        var admin = await Html.PostFormAsync(b, "/setup", "/setup?handler=admin", new() { ["UserName"] = "boss", ["Password"] = "boss-password", ["Confirm"] = "boss-password" });
        Assert.Equal("/setup", admin.Headers.Location!.OriginalString);
        // 已經登入，進到 AI 來源這一步
        Assert.Contains("AI 來源", await b.GetStringAsync("/setup"));
        var ai = await Html.PostFormAsync(b, "/setup", "/setup?handler=ai", new()
        {
            ["Form.Kind"] = "OpenAiCompatible", ["Form.Name"] = "本機", ["Form.Endpoint"] = "http://127.0.0.1:9/v1", ["Form.ModelDefault"] = "qwen",
            ["Form.MaxConcurrency"] = "2", ["Form.TimeoutSeconds"] = "30", ["Form.IsDefault"] = "true", ["Action"] = "save",
        });
        Assert.Equal("/", ai.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await b.GetAsync("/")).StatusCode);
        Assert.Contains("\"ok\"", await b.GetStringAsync("/health"));

        // 完成後：沒登入的人進不了精靈，也不能改資料庫
        var anon = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal("/login", (await anon.GetAsync("/setup")).Headers.Location!.OriginalString);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        Assert.Equal(1, await db.AdminUsers.CountAsync());
        Assert.Equal("本機", (await db.AiProviders.SingleAsync()).Name);
    }
}

internal static class RespExt
{
    public static async Task<JsonNode> Json2(this HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
}
