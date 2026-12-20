using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;
using RoleStage.Server.Pages.Stages;

namespace RoleStage.Server.Tests;

/// <summary>其他 AI 照匯入引導寫的場景檔：引導裡的範例要能直接匯入，新角色和場次、對話一起建立。</summary>
public class ScenarioImportTests(TestFactory f) : IClassFixture<TestFactory>
{
    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>引導裡的範例 JSON（docs/import-guide.md）。</summary>
    private static string Example
    {
        get
        {
            var g = ImportGuideModel.Guide;
            return Regex.Match(g[g.IndexOf("## 範例", StringComparison.Ordinal)..], "```json\\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;
        }
    }

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient b, string text)
        => await Html.PostFormAsync(b, "/stages", "/stages?handler=import", new Dictionary<string, string> { ["text"] = text });

    /// <summary>逐一決定畫面（/roles/convert）的開機資料。</summary>
    internal static async Task<System.Text.Json.Nodes.JsonNode> BootAsync(HttpClient b, string url)
    {
        var html = await b.GetStringAsync(url);
        return System.Text.Json.Nodes.JsonNode.Parse(Regex.Match(html, "<script id=\"cv-boot\" type=\"application/json\">(.*?)</script>", RegexOptions.Singleline).Groups[1].Value)!;
    }

    /// <summary>照逐一決定畫面送出：actions 是檔案裡每個角色（照順序）的處理方式。</summary>
    private static async Task<HttpResponseMessage> CommitAsync(HttpClient b, string token, System.Text.Json.Nodes.JsonArray fileRoles, params (string Action, string? Name)[] actions)
    {
        var roles = fileRoles.Select((x, i) => new
        {
            action = actions[i].Action, name = actions[i].Name ?? x!["name"]!.GetValue<string>(), srcName = x!["name"]!.GetValue<string>(),
            labels = new[] { x["name"]!.GetValue<string>() }, tier = "default", color = "",
            persona = x["persona"]?.GetValue<string>() ?? "", skills = x["skills"]?.GetValue<string>() ?? "", style = x["style"]?.GetValue<string>() ?? "", memory = x["memory"]?.GetValue<string>() ?? "", srcId = (string?)null,
        }).ToArray();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/conversation/commit")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { pk = true, roomName = "", topic = "", makeRoom = false, scene = token, roles, merges = Array.Empty<object>(), messages = Array.Empty<object>() }),
        };
        req.Headers.Add("X-RoleStage", "1");
        return await b.SendAsync(req);
    }

    private async Task CleanAsync()
        => await f.DbAsync(async db =>
        {
            await db.Stages.Where(s => s.Name == "週五急單協調").ExecuteDeleteAsync();
            await db.Roles.Where(r => r.Name == "林組長" || r.Name == "Amy").ExecuteDeleteAsync();
            return 0;
        });

    [Fact]
    public async Task 引導裡的範例_連同AI的說明文字貼上_一起建立角色場次與對話()
    {
        await CleanAsync();
        Assert.Contains("\"format\": \"multi-role-chat\"", Example);
        var b = Browser();
        await Html.LoginAsync(b);
        var reply = "好的，以下是依照格式寫的場景檔：\n\n```json\n" + Example + "```\n\n匯入後角色會接著聊。";
        var r = await ImportAsync(b, reply);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.StartsWith("/host/", r.Headers.Location!.OriginalString);
        var id = int.Parse(r.Headers.Location!.OriginalString.Split('/').Last());
        Assert.Contains("新建角色：林組長、Amy", await b.GetStringAsync("/host/" + id));

        var lin = await f.DbAsync(db => db.Roles.SingleAsync(x => x.Name == "林組長"));
        Assert.Equal(["組長"], lin.AliasList());
        Assert.StartsWith("倉儲物流組長", lin.Persona);
        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).ThenInclude(x => x.Role).Include(x => x.Humans).Include(x => x.Documents).SingleAsync(x => x.Id == id));
        Assert.Equal(StageStatus.Open, s.Status);
        Assert.Equal((20, 6), (s.LimitMinutes, s.MaxTurns));
        Assert.StartsWith("決定接或不接", s.Goal);
        Assert.Equal(["林組長", "Amy"], s.Roles.OrderBy(x => x.Position).Select(x => x.Role.Name));
        Assert.StartsWith("如果要接", s.Roles.Single(x => x.Role.Name == "林組長").Brief);
        Assert.Equal([("host", "營運經理", "最後拍板的人，由使用者本人扮演")], s.Humans.Select(h => (h.ExternalId, h.Name, h.Identity)));
        Assert.Equal([lin.Id], s.Documents.Single().VisibleRoleIdList());
        var msgs = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id).OrderBy(m => m.Seq).ToListAsync());
        Assert.Equal([MessageKind.Narration, MessageKind.Human, MessageKind.Role, MessageKind.Role, MessageKind.Role, MessageKind.Role], msgs.Select(m => m.Kind));
        Assert.Equal(lin.Id, msgs[^1].RoleId);

        // 匯入後角色接著聊：林組長認得自己說過的話，看得到交代與只給他的資料
        f.Ai.Respond = _ => FakeAi.Silent();
        var c = await f.ClientAsync(hostAccess: true);
        await f.DbAsync(async db => { (await db.Stages.FirstAsync(x => x.Id == id)).QuietSeconds = 0; await db.SaveChangesAsync(); return 0; });
        var web = Browser();
        await Html.LoginAsync(web);
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/stages/{id}/host/as-human") { Content = System.Net.Http.Json.JsonContent.Create(new { human = new { externalId = "host", name = "營運經理" }, text = "那人力怎麼補？" }) };
        req.Headers.Add("X-RoleStage", "1");
        (await web.SendAsync(req)).EnsureSuccessStatusCode();
        await f.IdleAsync(id);
        var prompt = f.Ai.Prompts.Last(p => FakeAi.For(p, "林組長"));
        Assert.Contains("[林組長（你）] 800 箱誰來揀？你嗎？", prompt);
        Assert.Contains("[營運經理] 那人力怎麼補？", prompt);
        Assert.Contains("單日最大出貨量約 450 箱", prompt);
        Assert.DoesNotContain("單日最大出貨量約 450 箱", f.Ai.Prompts.Last(p => FakeAi.For(p, "Amy")));
    }

    [Fact]
    public async Task 角色庫已有同名角色_先逐一決定_沿用覆蓋或另外新建()
    {
        await CleanAsync();
        var old = await f.AddRoleAsync("林組長", persona: "角色庫原本的人格", aliases: ["組長"]);
        var b = Browser();
        await Html.LoginAsync(b);

        // 有相符的角色：先到逐一決定的畫面，還沒有建立任何東西
        var r = await ImportAsync(b, Example);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var url = r.Headers.Location!.OriginalString;
        Assert.StartsWith("/roles/convert?scene=", url);
        Assert.Equal(0, await f.DbAsync(db => db.Stages.CountAsync(x => x.Name == "週五急單協調")));
        Assert.Equal(0, await f.DbAsync(db => db.Roles.CountAsync(x => x.Name == "Amy")));
        var boot = await BootAsync(b, url);
        var fileRoles = boot["scene"]!["roles"]!.AsArray();
        Assert.Equal(["林組長", "Amy"], fileRoles.Select(x => x!["name"]!.GetValue<string>()));
        Assert.Equal(["週五急單協調"], boot["scene"]!["rooms"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Null(fileRoles[0]!["thoughts"]);

        // 沿用角色庫的林組長，Amy 新建
        var token = url.Split('=')[1];
        var c = await CommitAsync(b, token, fileRoles, ("use:" + old.Id, null), ("new", null));
        Assert.Equal(HttpStatusCode.OK, c.StatusCode);
        var id = (await c.Json())["stageId"]!.GetValue<int>();
        var host = await b.GetStringAsync("/host/" + id);
        Assert.Contains("角色：新建 1 個、沿用角色庫的 1 個。已匯入 1 場", host);
        Assert.Equal("角色庫原本的人格", await f.DbAsync(db => db.Roles.Where(x => x.Id == old.Id).Select(x => x.Persona).SingleAsync()));
        Assert.Equal(1, await f.DbAsync(db => db.Roles.CountAsync(x => x.Name == "林組長")));
        var amy = await f.DbAsync(db => db.Roles.SingleAsync(x => x.Name == "Amy"));
        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).Include(x => x.Documents).SingleAsync(x => x.Id == id));
        Assert.Equal([old.Id, amy.Id], s.Roles.OrderBy(x => x.Position).Select(x => x.RoleId));
        Assert.StartsWith("如果要接", s.Roles.Single(x => x.RoleId == old.Id).Brief);
        Assert.Equal([old.Id], s.Documents.Single().VisibleRoleIdList());
        Assert.Equal(old.Id, await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id).OrderBy(m => m.Seq).Select(m => m.RoleId).LastAsync()));
        // 權杖用過就失效
        Assert.Equal(HttpStatusCode.Gone, (await CommitAsync(b, token, fileRoles, ("use:" + old.Id, null), ("use:" + amy.Id, null))).StatusCode);

        // 再匯入一次：兩個都相符。林組長覆蓋（存一版），Amy 另外新建成別的名字，場次裡的 Amy 指向新的角色
        url = (await ImportAsync(b, Example)).Headers.Location!.OriginalString;
        fileRoles = (await BootAsync(b, url))["scene"]!["roles"]!.AsArray();
        c = await CommitAsync(b, url.Split('=')[1], fileRoles, ("ow:" + old.Id, null), ("new", "Amy（新）"));
        id = (await c.Json())["stageId"]!.GetValue<int>();
        Assert.StartsWith("倉儲物流組長", await f.DbAsync(db => db.Roles.Where(x => x.Id == old.Id).Select(x => x.Persona).SingleAsync()));
        Assert.Equal("角色庫原本的人格", await f.DbAsync(db => db.RoleVersions.Where(x => x.RoleId == old.Id).Select(x => x.Persona).SingleAsync()));
        var amy2 = await f.DbAsync(db => db.Roles.SingleAsync(x => x.Name == "Amy（新）"));
        Assert.Equal([old.Id, amy2.Id], await f.DbAsync(db => db.StageRoles.Where(x => x.StageId == id).OrderBy(x => x.Position).Select(x => x.RoleId).ToListAsync()));
        Assert.Contains(amy2.Id, await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id && m.RoleId != null).Select(m => m.RoleId!.Value).ToListAsync()));
        await f.DbAsync(async db => { await db.Roles.Where(x => x.Name == "Amy（新）").ExecuteDeleteAsync(); return 0; });
    }

    [Fact]
    public async Task 過期的匯入_提示重新匯入()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var boot = await BootAsync(b, "/roles/convert?scene=nope");
        Assert.Contains("已經過期", boot["err"]!.GetValue<string>());
        Assert.Null(boot["scene"]);
        Assert.Equal(HttpStatusCode.Gone, (await CommitAsync(b, "nope", [])).StatusCode);
    }

    [Fact]
    public async Task 不是合法的JSON時說出位置()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        await ImportAsync(b, "{\n  \"format\": \"multi-role-chat\",\n  \"rooms\": [ { \"name\": \"x\" \"topic\": \"少了逗號\" } ]\n}");
        var page = await b.GetStringAsync("/stages");
        Assert.Contains("不是有效的 JSON（第 3 行", page);
    }

    [Fact]
    public async Task 引導頁_可以附上角色名稱_不含設定()
    {
        var role = await f.AddRoleAsync("引導測試角色" + Guid.NewGuid().ToString("N")[..4], persona: "不該出現在引導裡的人格", aliases: ["小名甲"]);
        var b = Browser();
        await Html.LoginAsync(b);
        var plain = await b.GetStringAsync("/stages/import-guide");
        Assert.Contains("RoleStage 場景檔撰寫指引", plain);
        Assert.DoesNotContain(role.Name, plain);
        var withRoles = await b.GetStringAsync("/stages/import-guide?roles=true");
        Assert.Contains("- " + role.Name + "（別名：小名甲）", withRoles);
        Assert.DoesNotContain("不該出現在引導裡的人格", withRoles);
        var dl = await b.GetAsync("/stages/import-guide?download=true&roles=true");
        Assert.Equal("text/markdown", dl.Content.Headers.ContentType!.MediaType);
        Assert.Contains("/stages/import-guide", await b.GetStringAsync("/stages"));
    }
}
