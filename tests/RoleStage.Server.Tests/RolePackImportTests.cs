using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Tests;

/// <summary>其他 AI 照角色包引導寫的角色包：不論從哪裡匯入，都先到逐一決定的畫面（和成品一樣），不直接寫進角色庫。</summary>
public class RolePackImportTests(TestFactory f) : IClassFixture<TestFactory>
{
    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>引導裡的範例 JSON（docs/role-pack-guide.md）。</summary>
    private static string Example
    {
        get
        {
            var g = Guides.RolePack;
            return Regex.Match(g[g.IndexOf("## 範例", StringComparison.Ordinal)..], "```json\\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;
        }
    }

    [Fact]
    public async Task 引導裡的範例_連同AI的說明文字從場次頁匯入_先到逐一決定的畫面()
    {
        Assert.Contains("\"format\": \"multi-role-chat-roles\"", Example);
        Assert.DoesNotContain("\"id\"", Example);
        Assert.Equal(2, System.Text.Json.Nodes.JsonNode.Parse(Example)!["roles"]!.AsArray().Count);
        var b = Browser();
        await Html.LoginAsync(b);
        var reply = "好的，以下是整理出來的角色包：\n\n```json\n" + Example + "```\n\n匯入時可以選擇整合或覆蓋。";
        var before = await f.DbAsync(db => db.Roles.CountAsync());
        var r = await Html.PostFormAsync(b, "/stages", "/stages?handler=import", new Dictionary<string, string> { ["text"] = reply });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var url = r.Headers.Location!.OriginalString;
        Assert.StartsWith("/roles/convert?pending=", url);
        Assert.Equal(before, await f.DbAsync(db => db.Roles.CountAsync()));
        var boot = await ScenarioImportTests.BootAsync(b, url);
        Assert.True(boot["autostart"]!.GetValue<bool>());
        Assert.Contains("\"name\": \"鄭課長\"", boot["text"]!.GetValue<string>());
        Assert.Contains("\"multi-role-chat-roles\"", boot["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task 角色庫頁沒有略過逐一決定的直接匯入()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var page = await b.GetStringAsync("/roles");
        Assert.DoesNotContain("handler=import", page);
        Assert.Contains("action=\"/roles/convert\"", page);
    }

    [Fact]
    public async Task 角色包引導頁_可附上角色名稱但不附設定()
    {
        var role = await f.DbAsync(async db =>
        {
            var r = new Role { Key = "rpg" + Guid.NewGuid().ToString("N")[..8], Name = "引導測試" + Random.Shared.Next(1000, 9999), Aliases = "小名乙", Persona = "不該出現在角色包引導裡的人格" };
            r.NormalizedName = r.Name.ToUpperInvariant();
            db.Roles.Add(r);
            await db.SaveChangesAsync();
            return r;
        });
        var b = Browser();
        await Html.LoginAsync(b);
        var plain = await b.GetStringAsync("/roles/pack-guide");
        Assert.Contains("RoleStage 角色包撰寫指引", plain);
        Assert.DoesNotContain(role.Name, plain);
        var withRoles = await b.GetStringAsync("/roles/pack-guide?roles=true");
        Assert.Contains("- " + role.Name + "（別名：小名乙）", withRoles);
        Assert.DoesNotContain("不該出現在角色包引導裡的人格", withRoles);
        var dl = await b.GetAsync("/roles/pack-guide?download=true&roles=true");
        Assert.Equal("text/markdown", dl.Content.Headers.ContentType!.MediaType);
        Assert.Contains("/roles/pack-guide", await b.GetStringAsync("/roles"));
    }
}
