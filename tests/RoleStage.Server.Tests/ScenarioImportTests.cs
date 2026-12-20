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

    private async Task<HttpResponseMessage> ImportAsync(HttpClient b, string text, bool update = false)
    {
        var form = new Dictionary<string, string> { ["text"] = text };
        if (update) form["updateSameName"] = "true";
        return await Html.PostFormAsync(b, "/stages", "/stages?handler=import", form);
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
    public async Task 角色庫已有同名角色_預設沿用_勾選才更新()
    {
        await CleanAsync();
        var old = await f.AddRoleAsync("林組長", persona: "角色庫原本的人格");
        var b = Browser();
        await Html.LoginAsync(b);
        var r = await ImportAsync(b, Example);
        var id = int.Parse(r.Headers.Location!.OriginalString.Split('/').Last());
        Assert.Contains("沿用角色庫的：林組長", await b.GetStringAsync("/host/" + id));
        Assert.Equal(1, await f.DbAsync(db => db.Roles.CountAsync(x => x.Name == "林組長")));
        Assert.Equal("角色庫原本的人格", await f.DbAsync(db => db.Roles.Where(x => x.Id == old.Id).Select(x => x.Persona).SingleAsync()));
        Assert.Contains(old.Id, await f.DbAsync(db => db.StageRoles.Where(x => x.StageId == id).Select(x => x.RoleId).ToListAsync()));

        await ImportAsync(b, Example, update: true);
        Assert.Equal(1, await f.DbAsync(db => db.Roles.CountAsync(x => x.Name == "林組長")));
        Assert.StartsWith("倉儲物流組長", await f.DbAsync(db => db.Roles.Where(x => x.Id == old.Id).Select(x => x.Persona).SingleAsync()));
        Assert.Equal("角色庫原本的人格", await f.DbAsync(db => db.RoleVersions.Where(x => x.RoleId == old.Id).Select(x => x.Persona).SingleAsync()));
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
