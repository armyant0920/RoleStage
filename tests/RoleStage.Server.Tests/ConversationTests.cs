using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>從對話紀錄建立角色與場次、整合進既有角色、角色包逐一處理。</summary>
public class ConversationTests(TestFactory f) : IClassFixture<TestFactory>
{
    private async Task<HttpClient> AdminAsync()
    {
        var b = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        b.DefaultRequestHeaders.Add("X-RoleStage", "1");
        return b;
    }

    [Fact]
    public async Task 分析對話_只有管理員_要帶標頭_記進送出紀錄()
    {
        var anon = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/admin/conversation/analyze", new { text = "x" })).StatusCode);
        var key = await f.ClientAsync(hostAccess: true);
        Assert.Equal(HttpStatusCode.Unauthorized, (await key.PostAsJsonAsync("/api/admin/conversation/analyze", new { text = "x" })).StatusCode);

        var b = await AdminAsync();
        var noHeader = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(noHeader);
        Assert.Equal(HttpStatusCode.Forbidden, (await noHeader.PostAsJsonAsync("/api/admin/conversation/analyze", new { text = "小林：三週後上線沒問題，美玲：那是日期還是願望？" })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await b.PostAsJsonAsync("/api/admin/conversation/analyze", new { text = "太短" })).StatusCode);
        f.Ai.Respond = p => p.StartsWith("以下是一段多人對話紀錄", StringComparison.Ordinal)
            ? """{"roomName":"上線討論","topic":"決定上線日","host":null,"roles":[{"name":"小林","labels":["小林"],"persona":"樂觀","skills":"前端","style":"短","memory":"我說沒問題"}]}""" : "（不該用到）";
        var r = await b.PostJson("/api/admin/conversation/analyze", new { text = "小林：三週後上線沒問題\n美玲：那是日期還是願望？我要能跟上面交代的日子" });
        Assert.Null(r["error"]);
        Assert.Contains("上線討論", r["raw"]!.GetValue<string>());
        var log = await f.DbAsync(db => db.PromptLogs.SingleAsync(l => l.Id == r["logId"]!.GetValue<long>()));
        Assert.Equal(PromptPurpose.Analyze, log.Purpose);
        Assert.Contains("美玲：那是日期還是願望？", log.Prompt);
    }

    [Fact]
    public async Task 整合進既有角色_失敗時把新記憶接在後面()
    {
        var role = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4], persona: "保守", memory: "舊記憶");
        var b = await AdminAsync();
        f.Ai.Respond = p => p.StartsWith("你要整合同一個人的角色設定", StringComparison.Ordinal)
            ? """{"persona":"保守，但會追問日期","skills":"排程","style":"先問數字","memory":"舊記憶\n新的一則","changes":"補上追問日期的習慣"}""" : "（不該用到）";
        var m = await b.PostJson("/api/admin/conversation/merge", new { roleId = role.Id, srcs = new[] { new { persona = "追問日期", skills = "", style = "", memory = "小林的日期不可信" } }, lines = new[] { "那是日期還是願望？" }, roomName = "上線討論", pk = false });
        Assert.Equal("保守，但會追問日期", m["persona"]!.GetValue<string>());
        Assert.Equal("補上追問日期的習慣", m["changes"]!.GetValue<string>());
        Assert.Contains("- 那是日期還是願望？", f.Ai.Prompts.Last());

        f.Ai.Respond = _ => "!down";
        var bad = await b.PostJson("/api/admin/conversation/merge", new { roleId = role.Id, srcs = new[] { new { persona = "x", skills = "", style = "", memory = "小林的日期不可信" } }, roomName = "上線討論", pk = false });
        Assert.NotNull(bad["error"]);
        Assert.Equal("保守", bad["persona"]!.GetValue<string>());
        Assert.StartsWith("舊記憶\n【", bad["memory"]!.GetValue<string>());
        Assert.EndsWith(" 上線討論】小林的日期不可信", bad["memory"]!.GetValue<string>());
    }

    [Fact]
    public async Task 寫入_新建_整合_略過_開一場並放進原對話()
    {
        var old = await f.AddRoleAsync("老王" + Guid.NewGuid().ToString("N")[..4], persona: "舊人格", memory: "舊記憶");
        var b = await AdminAsync();
        var name = "小林" + Guid.NewGuid().ToString("N")[..4];
        var r = await b.PostJson("/api/admin/conversation/commit", new
        {
            pk = false, roomName = "上線討論", topic = "決定上線日", makeRoom = true,
            roles = new object[]
            {
                new { action = "new", name, labels = new[] { name, "林哥" }, tier = "default", color = "#ff2e7e", persona = "樂觀", skills = "前端", style = "短", memory = "我說沒問題" },
                new { action = old.Id.ToString(), name = "老王", labels = new[] { "王" }, tier = "default", color = "", persona = "", skills = "", style = "", memory = "" },
                new { action = "skip", name = "路人", labels = new[] { "路人" }, tier = "default", color = "", persona = "", skills = "", style = "", memory = "" },
            },
            merges = new[] { new { roleId = old.Id, idxs = new[] { 1 }, persona = "新人格", skills = "", style = "", memory = "舊記憶\n新記憶", newAliases = new[] { "王" } } },
            messages = new object[]
            {
                new { idx = (int?)null, host = true, name = "", text = "大家好" },
                new { idx = (int?)0, host = false, name, text = "三週後上線沒問題" },
                new { idx = (int?)1, host = false, name = "老王", text = "我不同意" },
                new { idx = (int?)2, host = false, name = "路人", text = "路過" },
            },
        });
        Assert.Equal(1, r["created"]!.GetValue<int>());
        Assert.Equal(1, r["updated"]!.GetValue<int>());
        var sid = r["stageId"]!.GetValue<int>();
        var created = await f.DbAsync(db => db.Roles.SingleAsync(x => x.Name == name));
        Assert.Equal(["林哥"], created.AliasList());
        var updated = await f.DbAsync(db => db.Roles.SingleAsync(x => x.Id == old.Id));
        Assert.Equal(("新人格", "舊記憶\n新記憶"), (updated.Persona, updated.Memory));
        Assert.Contains("王", updated.AliasList());
        var v = await f.DbAsync(db => db.RoleVersions.SingleAsync(x => x.RoleId == old.Id));
        Assert.Equal(("整合前（對話「上線討論」）", "舊人格"), (v.Reason, v.Persona));

        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).Include(x => x.Humans).SingleAsync(x => x.Id == sid));
        Assert.Equal("上線討論", s.Name);
        Assert.Equal(new[] { created.Id, old.Id }.Order(), s.Roles.Select(x => x.RoleId).Order());
        Assert.Contains(s.Humans, h => h.Name == "路人" && !h.Present);
        var msgs = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == sid).OrderBy(m => m.Seq).ToListAsync());
        Assert.Equal("以下是匯入的對話紀錄，共 4 則", msgs[0].Text);
        Assert.Equal([MessageKind.Human, MessageKind.Role, MessageKind.Role, MessageKind.Human], msgs.Skip(1).Take(4).Select(m => m.Kind));
        Assert.Equal("路人", msgs[4].SpeakerName);
        Assert.True(msgs[^1].HostOnly);
    }

    [Fact]
    public async Task 角色包逐一處理_覆蓋前存一版()
    {
        var old = await f.AddRoleAsync("覆蓋對象" + Guid.NewGuid().ToString("N")[..4], persona: "原本的人格");
        var b = await AdminAsync();
        var r = await b.PostJson("/api/admin/conversation/commit", new
        {
            pk = true, roomName = "", topic = "", makeRoom = true,
            roles = new[]
            {
                new { action = "ow:" + old.Id, name = old.Name, labels = new[] { old.Name }, tier = "default", color = "", persona = "匯入的人格", skills = "s", style = "t", memory = "m", srcId = "x1" },
                new { action = "new", name = "包裡的新角色" + Guid.NewGuid().ToString("N")[..4], labels = Array.Empty<string>(), tier = "complex", color = "#1673c9", persona = "p", skills = "", style = "", memory = "", srcId = "pack-key-" + Guid.NewGuid().ToString("N")[..6] },
            },
            merges = Array.Empty<object>(), messages = Array.Empty<object>(),
        });
        Assert.Null(r["stageId"]);
        Assert.Equal("匯入的人格", await f.DbAsync(db => db.Roles.Where(x => x.Id == old.Id).Select(x => x.Persona).SingleAsync()));
        Assert.Equal("覆蓋前（匯入角色）", await f.DbAsync(db => db.RoleVersions.Where(x => x.RoleId == old.Id).Select(x => x.Reason).SingleAsync()));
        Assert.Equal(1, await f.DbAsync(db => db.Roles.CountAsync(x => x.Key.StartsWith("pack-key-") && x.Tier == "complex")));
    }

    [Fact]
    public void 文字檔_UTF8_與_Big5_都讀得懂()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        const string t = "小林：三週後上線沒問題\n美玲：那是日期還是願望？";
        Assert.Equal(t, RoleStage.Server.Infrastructure.TextFiles.Decode(System.Text.Encoding.UTF8.GetBytes(t)));
        Assert.Equal(t, RoleStage.Server.Infrastructure.TextFiles.Decode(System.Text.Encoding.GetEncoding(950).GetBytes(t)));
        Assert.Equal(t, RoleStage.Server.Infrastructure.TextFiles.Decode([0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(t)]));
    }

    [Fact]
    public async Task 角色庫頁貼上或選檔_直接進到分析()
    {
        var b = await AdminAsync();
        var page = await b.GetStringAsync("/roles");
        Assert.Contains("action=\"/roles/convert\"", page);
        Assert.Contains(">分析對話<", page);
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var form = new MultipartFormDataContent
        {
            { new StringContent(await Html.TokenAsync(b, "/roles")), "__RequestVerificationToken" },
            { new ByteArrayContent(System.Text.Encoding.GetEncoding(950).GetBytes("小林：三週後上線沒問題\n美玲：那是日期還是願望？")), "file", "chat.txt" },
        };
        var r = await b.PostAsync("/roles/convert", form);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        static JsonNode Boot(string html)
        {
            var m = System.Text.RegularExpressions.Regex.Match(html, "<script id=\"cv-boot\" type=\"application/json\">(.*?)</script>", System.Text.RegularExpressions.RegexOptions.Singleline);
            return JsonNode.Parse(m.Groups[1].Value)!;
        }
        var boot = Boot(await r.Content.ReadAsStringAsync());
        Assert.Equal("小林：三週後上線沒問題\n美玲：那是日期還是願望？", boot["text"]!.GetValue<string>());
        Assert.True(boot["autostart"]!.GetValue<bool>());
        // 直接貼上也可以
        var r2 = await Html.PostFormAsync(b, "/roles", "/roles/convert", new() { ["text"] = "甲：你好\n乙：你好嗎" });
        Assert.Equal("甲：你好\n乙：你好嗎", Boot(await r2.Content.ReadAsStringAsync())["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task 頁面打得開()
    {
        var b = await AdminAsync();
        Assert.Contains("從對話紀錄建立角色", await b.GetStringAsync("/roles/convert"));
        Assert.Contains("/roles/convert", await b.GetStringAsync("/roles"));
    }
}
