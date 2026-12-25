using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Tests;

/// <summary>安全：登入失敗鎖定、兩步驟驗證（驗證碼不能重用、備用碼只能用一次）、改設定後舊的登入失效、連線來源清單、金鑰不能核准送出、安全紀錄。</summary>
public class SecurityTests(TestFactory f) : IClassFixture<TestFactory>
{
    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static Task<HttpResponseMessage> Login(HttpClient b, string user, string pw)
        => Html.PostFormAsync(b, "/login", "/login", new() { ["UserName"] = user, ["Password"] = pw });

    private async Task<string> AddAdminAsync()
    {
        var name = "sec" + Guid.NewGuid().ToString("N")[..6];
        var b = Browser();
        await Html.LoginAsync(b);
        await Html.PostFormAsync(b, "/account", "/account?handler=add", new() { ["newUser"] = name, ["newUserPassword"] = "pass-word-123" });
        return name;
    }

    [Fact]
    public void 驗證碼_與_RFC6238_的範例一致_來源清單比對()
    {
        // RFC 6238 附錄 B：金鑰 "12345678901234567890"、時間 59 秒 → 94287082（8 位數取後 6 位）
        var key = System.Text.Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("287082", Totp.Code(key, 59 / 30));
        Assert.Equal("081804", Totp.Code(key, 1111111109 / 30));
        var secret = Totp.Base32(key);
        Assert.Equal(key, Totp.FromBase32(secret));
        var now = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        Assert.Equal(1111111109 / 30, Totp.Verify(secret, "081 804", now, 0));
        Assert.Null(Totp.Verify(secret, "081804", now, 1111111109 / 30)); // 用過的不能再用
        Assert.Null(Totp.Verify(secret, "000000", now, 0));

        var list = NetworkGuard.Parse("100.64.0.0/10 # Tailscale\n192.168.1.20\n", out var errors);
        Assert.Empty(errors);
        Assert.True(NetworkGuard.Contains(list, IPAddress.Parse("100.101.102.103")));
        Assert.True(NetworkGuard.Contains(list, IPAddress.Parse("::ffff:192.168.1.20")));
        Assert.False(NetworkGuard.Contains(list, IPAddress.Parse("100.128.0.1")));
        Assert.False(NetworkGuard.Contains(list, IPAddress.Parse("192.168.1.21")));
        NetworkGuard.Parse("不是位址\n10.0.0.0/40", out errors);
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public async Task 連續失敗五次鎖住_鎖住時密碼對也不能登入_解鎖後可以_都記在安全紀錄()
    {
        var name = await AddAdminAsync();
        var b = Browser();
        for (var i = 0; i < 5; i++) Assert.Contains("帳號或密碼不正確", await (await Login(b, name, "wrong-" + i)).Content.ReadAsStringAsync());
        var locked = await Login(b, name, "pass-word-123");
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        Assert.Contains("暫時鎖住", await locked.Content.ReadAsStringAsync());
        Assert.True(await f.DbAsync(db => db.SecurityEvents.AnyAsync(e => e.Kind == "locked" && e.UserName == name)));
        await f.DbAsync(db => db.AdminUsers.Where(u => u.UserName == name).ExecuteUpdateAsync(x => x.SetProperty(u => u.LockedUntil, DateTime.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.Redirect, (await Login(b, name, "pass-word-123")).StatusCode);
        Assert.Equal(0, await f.DbAsync(db => db.AdminUsers.Where(u => u.UserName == name).Select(u => u.FailedLogins).FirstAsync()));
        Assert.Contains("登入失敗", await b.GetStringAsync("/account"));
    }

    [Fact]
    public async Task 兩步驟驗證_開啟後要驗證碼_驗證碼不能重用_備用碼只能用一次_其他裝置的登入失效()
    {
        var name = await AddAdminAsync();
        var a = Browser();
        var other = Browser();
        Assert.Equal(HttpStatusCode.Redirect, (await Login(a, name, "pass-word-123")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await Login(other, name, "pass-word-123")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/account")).StatusCode);

        await Html.PostFormAsync(a, "/account", "/account?handler=totpstart", new());
        var page = await a.GetStringAsync("/account");
        Assert.Contains("輸入設定金鑰", page);
        string secret;
        using (var scope = f.Services.CreateScope())
        {
            var protectedSecret = await f.DbAsync(db => db.AdminUsers.Where(u => u.UserName == name).Select(u => u.TotpSecret).FirstAsync());
            secret = scope.ServiceProvider.GetRequiredService<Secrets>().Unprotect(protectedSecret)!;
        }
        var bad = await Html.PostFormAsync(a, "/account", "/account?handler=totpconfirm", new() { ["code"] = "000000" });
        Assert.Contains("驗證碼不正確", await bad.Content.ReadAsStringAsync());
        string Code(int offset = 0) => Totp.Code(Totp.FromBase32(secret), Totp.StepOf(DateTimeOffset.UtcNow) + offset);
        Assert.Equal(HttpStatusCode.Redirect, (await Html.PostFormAsync(a, "/account", "/account?handler=totpconfirm", new() { ["code"] = Code() })).StatusCode);
        page = await a.GetStringAsync("/account");
        Assert.Contains("已開啟", page);
        var pre = System.Text.RegularExpressions.Regex.Match(page, "<pre[^>]*>([^<]*)</pre>").Groups[1].Value;
        var codes = pre.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        Assert.Equal(8, codes.Count);
        // 這個瀏覽器保持登入；另一個裝置的登入失效
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/account")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/account")).StatusCode);

        // 重新登入：密碼對了要再輸入驗證碼
        var c = Browser();
        var step1 = await Login(c, name, "pass-word-123");
        Assert.Equal("/login/2fa", step1.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, (await c.GetAsync("/account")).StatusCode); // 還沒登入
        var wrong = await Html.PostFormAsync(c, "/login/2fa", "/login/2fa", new() { ["Code"] = "123456" });
        Assert.Contains("驗證碼不正確", await wrong.Content.ReadAsStringAsync());
        // 開啟時用過的那一組不能再用：用下一組（時間格 +1，容許範圍內）
        Assert.Equal(HttpStatusCode.Redirect, (await Html.PostFormAsync(c, "/login/2fa", "/login/2fa", new() { ["Code"] = Code(1) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/account")).StatusCode);

        // 備用碼：用一次可以，第二次不行
        var d = Browser();
        await Login(d, name, "pass-word-123");
        Assert.Equal(HttpStatusCode.Redirect, (await Html.PostFormAsync(d, "/login/2fa", "/login/2fa", new() { ["Code"] = codes[0] })).StatusCode);
        Assert.Contains("備用碼還剩 7 個", await d.GetStringAsync("/account"));
        var e = Browser();
        await Login(e, name, "pass-word-123");
        Assert.Contains("驗證碼不正確", await (await Html.PostFormAsync(e, "/login/2fa", "/login/2fa", new() { ["Code"] = codes[0] })).Content.ReadAsStringAsync());
        Assert.True(await f.DbAsync(db => db.SecurityEvents.AnyAsync(x => x.Kind == "recovery-used" && x.UserName == name)));

        // 登出所有其他裝置
        await Html.PostFormAsync(a, "/account", "/account?handler=logoutall", new());
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/account")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await c.GetAsync("/account")).StatusCode);
    }

    [Fact]
    public async Task 來源清單不能把自己擋在外面以外的格式錯誤_金鑰不能核准送出()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var r = await Html.PostFormAsync(b, "/account", "/account?handler=allow", new() { ["allow"] = "隨便寫" });
        Assert.Contains("看不懂這幾行", await r.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await Html.PostFormAsync(b, "/account", "/account?handler=allow", new() { ["allow"] = "100.64.0.0/10" })).StatusCode);
        Assert.Equal("100.64.0.0/10", await f.DbAsync(db => db.AppSettings.Where(s => s.Key == NetworkGuard.Key).Select(s => s.Value).FirstAsync()));
        // 測試伺服器的請求沒有來源 IP（等同本機）：照樣可以用
        Assert.Equal(HttpStatusCode.OK, (await b.GetAsync("/account")).StatusCode);
        await Html.PostFormAsync(b, "/account", "/account?handler=allow", new() { ["allow"] = "" });

        // 金鑰不能核准送出
        var name = "擴充功能" + Guid.NewGuid().ToString("N")[..6];
        var c = await f.ClientAsync(name);
        var cid = await f.DbAsync(db => db.ApiClients.Where(x => x.Name == name).Select(x => x.Id).FirstAsync());
        var role = await f.AddRoleAsync("分身" + Guid.NewGuid().ToString("N")[..4]);
        var draftId = await f.DbAsync(async db =>
        {
            var d = new SocialDraft { ClientId = cid, Platform = "threads", RoleId = role.Id, Text = "草稿", Status = SocialDraftStatus.Draft, CreatedAt = DateTime.UtcNow };
            db.SocialDrafts.Add(d);
            await db.SaveChangesAsync();
            return d.Id;
        });
        Assert.True((await c.GetJson("/api/social/outbox?platform=threads"))["canApprove"]!.GetValue<bool>());
        await f.DbAsync(db => db.ApiClients.Where(x => x.Id == cid).ExecuteUpdateAsync(u => u.SetProperty(x => x.NoApprove, true)));
        Assert.False((await c.GetJson("/api/social/outbox?platform=threads"))["canApprove"]!.GetValue<bool>());
        var denied = await c.PostAsJsonAsync($"/api/social/drafts/{draftId}/approve", new { });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("approve_denied", (await denied.Content.ReadFromJsonAsync<JsonNode>())!["code"]!.GetValue<string>());
        Assert.Equal(SocialDraftStatus.Draft, await f.DbAsync(db => db.SocialDrafts.Where(x => x.Id == draftId).Select(x => x.Status).FirstAsync()));
        Assert.True(await f.DbAsync(db => db.SecurityEvents.AnyAsync(e => e.Kind == "approve-denied")));
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/relay/drafts/1/approve", new { })).StatusCode);
        // 用戶端頁可以切換
        await Html.PostFormAsync(b, "/clients", "/clients", new() { ["Id"] = cid.ToString(), ["Do"] = "approve" });
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync($"/api/social/drafts/{draftId}/approve", new { })).StatusCode);
    }
}
