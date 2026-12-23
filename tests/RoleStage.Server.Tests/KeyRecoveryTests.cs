using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>
/// 加密存放的金鑰在這台電腦解不開時（換了電腦、重新下載程式到別的資料夾）：AI 來源頁提示重新輸入；
/// 解不開的角色帳號不列給 ChatNow，ChatNow 重新建立帳號時就能重新登記。
/// </summary>
public class KeyRecoveryTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string Foreign = "CfDJ8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public async Task AI來源頁_金鑰解不開時提示重新輸入()
    {
        var id = await f.DbAsync(async db =>
        {
            var p = new AiProvider { Name = "別台電腦存的", Kind = AiProviderKind.OpenAiCompatible, Endpoint = "http://127.0.0.1:9/v1", ModelDefault = "m", ProtectedApiKey = Foreign, ApiKeyHint = "…abcd", TimeoutSeconds = 30, CreatedAt = DateTime.UtcNow };
            db.AiProviders.Add(p);
            await db.SaveChangesAsync();
            return p.Id;
        });
        var b = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var list = await b.GetStringAsync("/providers");
        Assert.Contains("有 AI 來源的金鑰無法解密", list);
        Assert.Contains("⚠ 金鑰無法解密，請重新輸入", list);
        Assert.Contains("已存的金鑰（…abcd）無法解密", await b.GetStringAsync("/providers/edit/" + id));
        await f.DbAsync(async db => { db.AiProviders.Remove(await db.AiProviders.FirstAsync(p => p.Id == id)); return await db.SaveChangesAsync(); });
    }

    [Fact]
    public async Task 測試連線後直接按儲存_用測試時輸入的金鑰()
    {
        var id = await f.DbAsync(async db =>
        {
            var p = new AiProvider { Name = "測試後儲存", Kind = AiProviderKind.OpenAiCompatible, Endpoint = "http://127.0.0.1:9/v1", ModelDefault = "m", ProtectedApiKey = Foreign, ApiKeyHint = "…abcd", TimeoutSeconds = 30, CreatedAt = DateTime.UtcNow };
            db.AiProviders.Add(p);
            await db.SaveChangesAsync();
            return p.Id;
        });
        var b = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var form = new Dictionary<string, string>
        {
            ["Form.Kind"] = "OpenAiCompatible", ["Form.Name"] = "測試後儲存", ["Form.Endpoint"] = "http://127.0.0.1:9/v1", ["Form.ModelDefault"] = "m",
            ["Form.MaxConcurrency"] = "3", ["Form.TimeoutSeconds"] = "30", ["Form.ApiKey"] = "sk-new-key-wxyz", ["Action"] = "test",
        };
        var r = await Html.PostFormAsync(b, "/providers/edit/" + id, "/providers/edit/" + id, form);
        var page = await r.Content.ReadAsStringAsync();
        // 瀏覽器不會把密碼欄位填回去；表單裡留著加密過的測試金鑰（不是明文）
        Assert.Contains("剛才測試用的金鑰（…wxyz）", page);
        Assert.DoesNotContain("sk-new-key-wxyz", page);
        var tested = System.Text.RegularExpressions.Regex.Match(page, "name=\"Form.TestedKey\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(tested);

        // 金鑰欄留空、按儲存：存下測試時的金鑰
        form["Form.ApiKey"] = "";
        form["Action"] = "";
        form["Form.TestedKey"] = System.Net.WebUtility.HtmlDecode(tested);
        form["Form.TestedKeyHint"] = "…wxyz";
        Assert.Equal(System.Net.HttpStatusCode.Redirect, (await Html.PostFormAsync(b, "/providers/edit/" + id, "/providers/edit/" + id, form)).StatusCode);
        Assert.DoesNotContain("有 AI 來源的金鑰無法解密", await b.GetStringAsync("/providers"));
        var secrets = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RoleStage.Server.Infrastructure.Secrets>(f.Services);
        var saved = await f.DbAsync(db => db.AiProviders.FirstAsync(p => p.Id == id));
        Assert.Equal(("sk-new-key-wxyz", "…wxyz"), (secrets.Unprotect(saved.ProtectedApiKey), saved.ApiKeyHint));
        await f.DbAsync(async db => { db.AiProviders.Remove(await db.AiProviders.FirstAsync(p => p.Id == id)); return await db.SaveChangesAsync(); });
    }

    [Fact]
    public async Task 角色帳號的權杖解不開時不列給ChatNow_重新登記後恢復()
    {
        var role = await f.AddRoleAsync("解不開" + Guid.NewGuid().ToString("N")[..4]);
        var c = await f.ClientAsync("ChatNow 金鑰");
        (await c.PutAsJsonAsync("/api/chatnow/connection", new { chatNowUrl = "http://chatnow.test/" })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/chatnow/role-bots/{role.Id}", new { botUserId = 8801, token = FakeChatNow.Token(8801), webhookSecret = "whsec_x" })).EnsureSuccessStatusCode();
        async Task<bool> Listed() => (await c.GetJson("/api/chatnow/role-bots")).AsArray().Any(x => x!["roleId"]!.GetValue<int>() == role.Id);
        Assert.True(await Listed());

        await f.DbAsync(async db => { (await db.ChatNowBots.FirstAsync(x => x.RoleId == role.Id)).Token = Foreign; return await db.SaveChangesAsync(); });
        Assert.False(await Listed());

        // ChatNow 重新建立帳號（沿用原帳號、重新產生權杖）並登記：恢復
        (await c.PutAsJsonAsync($"/api/chatnow/role-bots/{role.Id}", new { botUserId = 8801, token = FakeChatNow.Token(8801), webhookSecret = "whsec_y" })).EnsureSuccessStatusCode();
        Assert.True(await Listed());
    }
}
