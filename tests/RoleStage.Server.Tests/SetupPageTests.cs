using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>場景設定頁（開新場次、修改、另存）、範本、載入範例。</summary>
public class SetupPageTests(TestFactory f) : IClassFixture<TestFactory>
{
    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static string Data(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static int IdOf(HttpResponseMessage r) => int.Parse(r.Headers.Location!.OriginalString.Split('/').Last());

    [Fact]
    public async Task 開新場次_資料可見範圍_私下交代_真人()
    {
        var a = await f.AddRoleAsync("設定甲" + Guid.NewGuid().ToString("N")[..4]);
        var b = await f.AddRoleAsync("設定乙" + Guid.NewGuid().ToString("N")[..4]);
        var web = Browser();
        await Html.LoginAsync(web);
        Assert.Contains("<h1>開新場次</h1>", await web.GetStringAsync("/stages/setup"));
        var r = await Html.PostFormAsync(web, "/stages/setup", "/stages/setup", new()
        {
            ["Act"] = "create",
            ["Data"] = Data(new
            {
                name = "面試模擬", topic = "應徵後端工程師", hostName = "應徵者", hostAs = "候選人", roleIds = new[] { a.Id, b.Id },
                docs = new object[] { new { title = "履歷", text = "五年經驗", all = true }, new { title = "評分表", text = "只給甲看", all = false, vis = new[] { a.Id } }, new { title = "", text = "  " } },
                briefs = new Dictionary<string, string> { [a.Id.ToString()] = "重點問系統設計", [b.Id.ToString()] = "" },
                maxTurns = 3, quietSec = 2, thinkLite = true, thoughtsOn = false, limitMin = 30, goal = "問完三題", goalAuto = true,
            }),
        });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var id = IdOf(r);
        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).Include(x => x.Documents).Include(x => x.Humans).SingleAsync(x => x.Id == id));
        Assert.Equal(("面試模擬", "應徵後端工程師", 3, 2, true, false, 30, "問完三題", true), (s.Name, s.Topic, s.MaxTurns, s.QuietSeconds, s.ThinkLite, s.ThoughtsOn, s.LimitMinutes, s.Goal, s.GoalAuto));
        Assert.Equal(2, s.Documents.Count);
        Assert.Equal([a.Id], s.Documents.Single(d => d.Title == "評分表").VisibleRoleIdList());
        Assert.Equal("重點問系統設計", s.Roles.Single(x => x.RoleId == a.Id).Brief);
        Assert.Equal([("host", "應徵者", "候選人")], s.Humans.Select(h => (h.ExternalId, h.Name, h.Identity)));
        var sys = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id).Select(m => m.Text).ToListAsync());
        Assert.Contains(sys, t => t.StartsWith("聊天室開啟，參與者：", StringComparison.Ordinal));

        // 沒有角色就不能建立
        var bad = await Html.PostFormAsync(web, "/stages/setup", "/stages/setup", new() { ["Act"] = "create", ["Data"] = Data(new { name = "空的", roleIds = Array.Empty<int>() }) });
        Assert.Contains("至少選一個角色", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task 修改既有場次_記下改了什麼_另存成新場次()
    {
        var a = await f.AddRoleAsync("修改甲" + Guid.NewGuid().ToString("N")[..4]);
        var b = await f.AddRoleAsync("修改乙" + Guid.NewGuid().ToString("N")[..4]);
        var web = Browser();
        await Html.LoginAsync(web);
        var id = IdOf(await Html.PostFormAsync(web, "/stages/setup", "/stages/setup", new() { ["Act"] = "create", ["Data"] = Data(new { name = "週會", roleIds = new[] { a.Id }, maxTurns = 8, quietSec = 4 }) }));
        var page = await web.GetStringAsync("/stages/setup/" + id);
        Assert.Contains("場景設定：週會", page);
        var r = await Html.PostFormAsync(web, "/stages/setup/" + id, "/stages/setup/" + id, new()
        {
            ["Act"] = "save",
            ["Data"] = Data(new { name = "週會", topic = "新的場景", roleIds = new[] { b.Id }, briefs = new Dictionary<string, string> { [b.Id.ToString()] = "乙的交代" }, limitMin = 20, maxTurns = 8, quietSec = 4 }),
        });
        Assert.Equal("/host/" + id, r.Headers.Location!.OriginalString);
        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).SingleAsync(x => x.Id == id));
        Assert.Equal([b.Id], s.Roles.Select(x => x.RoleId));
        var sys = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id).OrderBy(m => m.Seq).Select(m => m.Text).ToListAsync());
        Assert.Contains(a.Name + " 離開了對話", sys);
        Assert.Contains(b.Name + " 加入了對話", sys);
        Assert.Contains("場景設定已更新", sys);
        Assert.Contains("討論限時改為 20 分鐘，從下一次發言開始計時", sys);

        var copy = await Html.PostFormAsync(web, "/stages/setup/" + id, "/stages/setup/" + id, new()
        {
            ["Act"] = "saveas", ["Data"] = Data(new { name = "週會", topic = "新的場景", roleIds = new[] { b.Id }, maxTurns = 8, quietSec = 4 }),
        });
        var cid = IdOf(copy);
        Assert.NotEqual(id, cid);
        Assert.Equal("週會（副本）", await f.DbAsync(db => db.Stages.Where(x => x.Id == cid).Select(x => x.Name).SingleAsync()));
    }

    [Fact]
    public async Task 主持連結進來的人可以改自己那一場_不能開新場次()
    {
        var a = await f.AddRoleAsync("連結設定" + Guid.NewGuid().ToString("N")[..4]);
        var c = await f.ClientAsync("ChatNow");
        var sid = (await c.PostJson("/api/stages", new { name = "一", roleIds = new[] { a.Id } }))["id"]!.GetValue<int>();
        var other = (await c.PostJson("/api/stages", new { name = "二", roleIds = new[] { a.Id } }))["id"]!.GetValue<int>();
        var link = await c.PostJson($"/api/stages/{sid}/host-link", new { hostExternalId = "u7" });
        var web = Browser();
        await web.GetAsync(new Uri(link["url"]!.GetValue<string>()).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, (await web.GetAsync("/stages/setup/" + sid)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync("/stages/setup/" + other)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync("/stages/setup")).StatusCode);
        Assert.DoesNotContain("另存成新場次", await web.GetStringAsync("/stages/setup/" + sid));
    }

    [Fact]
    public async Task 載入範例_四個角色與一場討論_重複載入不重複建角色()
    {
        var web = Browser();
        await Html.LoginAsync(web);
        var r = await Html.PostFormAsync(web, "/stages", "/stages?handler=demo", []);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var id = IdOf(r);
        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).ThenInclude(x => x.Role).SingleAsync(x => x.Id == id));
        Assert.Equal(["阿哲", "美玲", "Kevin", "雅婷"], s.Roles.OrderBy(x => x.Position).Select(x => x.Role.Name));
        await Html.PostFormAsync(web, "/stages", "/stages?handler=demo", []);
        Assert.Equal(1, await f.DbAsync(db => db.Roles.CountAsync(x => x.Name == "阿哲")));
    }

    /// <summary>場景設定頁的開機資料（setup-boot）。</summary>
    private static System.Text.Json.Nodes.JsonNode Boot(string html)
        => System.Text.Json.Nodes.JsonNode.Parse(System.Text.RegularExpressions.Regex.Match(html, "<script id=\"setup-boot\" type=\"application/json\">(.*?)</script>", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value)!;

    [Fact]
    public async Task 挑參與者時看得到角色設定_主持人只看得到這一場的角色()
    {
        var mine = await f.AddRoleAsync("場內的" + Guid.NewGuid().ToString("N")[..4], persona: "場內角色的人格", memory: "場內角色的記憶");
        var other = await f.AddRoleAsync("場外的" + Guid.NewGuid().ToString("N")[..4], persona: "場外角色的人格不該給主持人");
        var c = await f.ClientAsync("ChatNow");
        var id = (await c.PostJson("/api/stages", new { name = "設定可見", roleIds = new[] { mine.Id } }))["id"]!.GetValue<int>();

        // 管理員：每個角色都有設定
        var admin = Browser();
        await Html.LoginAsync(admin);
        var roles = Boot(await admin.GetStringAsync("/stages/setup"))["roles"]!.AsArray();
        Assert.Equal("場外角色的人格不該給主持人", roles.Single(r => r!["id"]!.GetValue<int>() == other.Id)!["info"]!["persona"]!.GetValue<string>());

        // 主持連結：只有這一場的角色有設定，其他角色只有名字
        var link = new Uri((await c.PostJson($"/api/stages/{id}/host-link", new { hostExternalId = "u9" }))["url"]!.GetValue<string>());
        var host = Browser();
        await host.GetAsync(link.PathAndQuery);
        var html = await host.GetStringAsync("/stages/setup/" + id);
        Assert.DoesNotContain("場外角色的人格不該給主持人", html);
        roles = Boot(html)["roles"]!.AsArray();
        Assert.Equal("場內角色的記憶", roles.Single(r => r!["id"]!.GetValue<int>() == mine.Id)!["info"]!["memory"]!.GetValue<string>());
        Assert.Null(roles.Single(r => r!["id"]!.GetValue<int>() == other.Id)!["info"]);
    }
}
