using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Tests;

/// <summary>其他 AI 照角色包引導寫的角色包：引導裡的範例要能直接匯入；沒有 id 的角色照名稱或別名對到角色庫，不重複建立。</summary>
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

    private static async Task<string> ImportAsync(HttpClient b, string json, bool memory = true)
    {
        var form = new Dictionary<string, string> { ["Json"] = json };
        if (memory) form["IncludeMemory"] = "true";
        var r = await Html.PostFormAsync(b, "/roles", "/roles?handler=import", form);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync());
    }

    private async Task CleanAsync()
        => await f.DbAsync(async db =>
        {
            await db.Roles.Where(r => r.Name == "鄭課長" || r.Name == "Iris" || r.Name.StartsWith("撞名")).ExecuteDeleteAsync();
            return 0;
        });

    [Fact]
    public async Task 引導裡的範例_連同AI的說明文字貼上_建立角色_再匯入不重複()
    {
        await CleanAsync();
        Assert.Contains("\"format\": \"multi-role-chat-roles\"", Example);
        Assert.DoesNotContain("\"id\"", Example);
        var b = Browser();
        await Html.LoginAsync(b);
        var reply = "好的，以下是整理出來的角色包：\n\n```json\n" + Example + "```\n\n匯入時可以選擇整合或覆蓋。";
        var page = await ImportAsync(b, reply);
        Assert.Contains("匯入完成：新增 2 個（鄭課長、Iris）、更新 0 個", page);

        var zheng = await f.DbAsync(db => db.Roles.SingleAsync(x => x.Name == "鄭課長"));
        Assert.Equal(["老鄭", "鄭哥"], zheng.AliasList());
        Assert.StartsWith("物流中心倉儲課長", zheng.Persona);
        Assert.Contains("代表性原話：「", zheng.Style);
        Assert.StartsWith("去年雙十一", zheng.Memory);
        Assert.Equal("default", zheng.Tier);

        // 同一份再匯入：照名字對到原本的角色，內容沒變就不另存一版
        page = await ImportAsync(b, reply);
        Assert.Contains("新增 0 個、更新 2 個（鄭課長、Iris；內容有變的，更新前已存一版）", page);
        Assert.Equal(1, await f.DbAsync(db => db.Roles.CountAsync(x => x.Name == "鄭課長")));
        Assert.Equal(1, await f.DbAsync(db => db.Roles.CountAsync(x => x.Name == "Iris")));
        Assert.Equal(0, await f.DbAsync(db => db.RoleVersions.CountAsync(x => x.RoleId == zheng.Id)));
    }

    [Fact]
    public async Task 用別名補充既有角色_沒寫的欄位與空白記憶保留原本的內容_更新前存一版()
    {
        await CleanAsync();
        var b = Browser();
        await Html.LoginAsync(b);
        await ImportAsync(b, Example);
        var before = await f.DbAsync(db => db.Roles.AsNoTracking().SingleAsync(x => x.Name == "鄭課長"));

        const string update = """
        {"format":"multi-role-chat-roles","version":1,"roles":[
          {"name":"老鄭","persona":"物流中心倉儲課長，最近被指派帶新的自動倉專案，態度從反對變成半信半疑。","memory":"",}
        ]}
        """;
        var page = await ImportAsync(b, update);
        Assert.Contains("更新 1 個（鄭課長（檔案裡叫老鄭）", page);
        var after = await f.DbAsync(db => db.Roles.AsNoTracking().SingleAsync(x => x.Id == before.Id));
        Assert.StartsWith("物流中心倉儲課長，最近", after.Persona);
        Assert.Equal(before.Skills, after.Skills);
        Assert.Equal(before.Style, after.Style);
        Assert.Equal(before.Memory, after.Memory);
        Assert.Equal(before.AliasList(), after.AliasList());
        var v = await f.DbAsync(db => db.RoleVersions.SingleAsync(x => x.RoleId == before.Id));
        Assert.Equal("覆蓋前（匯入角色）", v.Reason);
        Assert.Equal(before.Persona, v.Persona);
    }

    [Fact]
    public async Task 名字對到多個角色時略過_JSON壞掉時指出位置()
    {
        await CleanAsync();
        await f.DbAsync(async db =>
        {
            db.Roles.Add(new Role { Key = "rdup1", Name = "撞名一", NormalizedName = "撞名一", Aliases = "小撞" });
            db.Roles.Add(new Role { Key = "rdup2", Name = "撞名二", NormalizedName = "撞名二", Aliases = "小撞" });
            return await db.SaveChangesAsync();
        });
        var b = Browser();
        await Html.LoginAsync(b);
        var page = await ImportAsync(b, """{"format":"multi-role-chat-roles","version":1,"roles":[{"name":"小撞","persona":"不該寫進任何人"}]}""");
        Assert.Contains("略過 小撞（角色庫有 2 個角色同名或別名相同", page);
        Assert.Equal(0, await f.DbAsync(db => db.Roles.CountAsync(x => x.Persona == "不該寫進任何人")));

        page = await ImportAsync(b, "{\n  \"format\": \"multi-role-chat-roles\",\n  \"roles\": [ { \"name\": \"x\" \"persona\": \"少了逗號\" } ]\n}");
        Assert.Contains("不是有效的 JSON（第 3 行", page);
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
