using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>附圖：上傳、訊息與資料的附圖、送給模型、可見範圍、洩漏檢查、不接受圖片的來源、備份。</summary>
public class ImageTests(TestFactory f) : IClassFixture<TestFactory>
{
    // 1×1 的 PNG
    private const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private async Task SupportsImages(bool on)
        => await f.DbAsync(async db => { foreach (var p in db.AiProviders) p.SupportsImages = on; await db.SaveChangesAsync(); return 0; });

    private async Task<(HttpClient C, int Id, Role A, Role B, long DocImg)> StageAsync()
    {
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4]);
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4]);
        var c = await f.ClientAsync(hostAccess: true);
        var id = (await c.PostJson("/api/stages", new { name = "設計審查", roleIds = new[] { a.Id, b.Id }, quietSeconds = 0, maxTurns = 1 }))["id"]!.GetValue<int>();
        var doc = (await c.PostJson($"/api/stages/{id}/host/images", new { data = Png }))["id"]!.GetValue<long>();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/documents", new[] { new { title = "內部截圖", text = "", visibleToAll = false, visibleRoleIds = new[] { a.Id }, imageIds = new[] { doc } } })).EnsureSuccessStatusCode();
        return (c, id, a, b, doc);
    }

    [Fact]
    public async Task 訊息附圖_用戶端拿得到_資料附圖拿不到()
    {
        await SupportsImages(false);
        var (c, id, _, _, doc) = await StageAsync();
        var up = await c.PostAsJsonAsync($"/api/stages/{id}/images", new { data = Png });
        Assert.Equal(HttpStatusCode.Created, up.StatusCode);
        var img = (await up.Json())["id"]!.GetValue<long>();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync($"/api/stages/{id}/images", new { data = "data:text/plain;base64,aGk=" })).StatusCode);
        f.Ai.Respond = _ => FakeAi.Silent();
        while (f.Ai.Calls.TryDequeue(out _)) { }
        var m = await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "", imageIds = new[] { img } });
        Assert.Equal(img, m["imageIds"]![0]!.GetValue<long>());
        await f.IdleAsync(id);
        var got = await c.GetAsync($"/api/stages/{id}/images/{img}");
        Assert.Equal(HttpStatusCode.OK, got.StatusCode);
        Assert.Equal("image/png", got.Content.Headers.ContentType!.MediaType);
        // 資料的附圖是私密內容
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/api/stages/{id}/images/{doc}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/stages/{id}/host/images/{doc}")).StatusCode);
        // 別的用戶端拿不到
        var other = await f.ClientAsync("別人");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/stages/{id}/images/{img}")).StatusCode);
        // 沒有圖的來源：提示裡標〔圖片，未附上〕，不送圖
        Assert.NotEmpty(f.Ai.Calls);
        Assert.All(f.Ai.Calls, x => Assert.Equal(0, x.Images));
        Assert.Contains("[小林]  〔圖片，未附上〕", f.Ai.Prompts.Last(p => p.Contains("【聊天室】設計審查")));
    }

    [Fact]
    public async Task 送圖給看得到的角色_洩漏檢查_不接受圖片時改成不帶圖()
    {
        await SupportsImages(true);
        try
        {
            var (c, id, a, b, doc) = await StageAsync();
            var img = (await c.PostJson($"/api/stages/{id}/images", new { data = Png }))["id"]!.GetValue<long>();
            while (f.Ai.Calls.TryDequeue(out _)) { }
            f.Ai.Respond = _ => FakeAi.Silent();
            await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "看這張", imageIds = new[] { img } });
            await f.IdleAsync(id);
            var calls = f.Ai.Calls.ToList();
            var ca = calls.Last(x => FakeAi.For(x.Prompt, a.Name));
            var cb = calls.Last(x => FakeAi.For(x.Prompt, b.Name));
            // 阿哲看得到資料附圖：資料 1 張＋訊息 1 張；美玲只有訊息那張
            Assert.Equal(2, ca.Images);
            Assert.Equal(1, cb.Images);
            Assert.Contains("《內部截圖》\n附圖：〔圖片 #1〕", ca.Prompt);
            Assert.Contains("[小林] 看這張 〔圖片 #2〕", ca.Prompt);
            Assert.DoesNotContain("內部截圖", cb.Prompt);
            Assert.Contains("[小林] 看這張 〔圖片 #1〕", cb.Prompt);
            var logs = await f.DbAsync(db => db.PromptLogs.Where(l => l.StageId == id && l.Purpose == PromptPurpose.Role).ToListAsync());
            Assert.All(logs, l => Assert.Equal("", l.Leaks));
            Assert.Contains(logs, l => l.RoleId == a.Id && l.ImageIds == doc + "," + img);
            Assert.Contains(logs, l => l.RoleId == b.Id && l.ImageIds == img.ToString());
            // 送出紀錄的詳細頁看得到隨附的圖片
            var web = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            await Html.LoginAsync(web);
            var detail = await web.GetStringAsync("/logs/detail/" + logs.First(l => l.RoleId == a.Id).Id);
            Assert.Contains("隨附的圖片（2 張）", detail);
            Assert.Contains("/api/admin/images/" + img, detail);

            // 不接受圖片的來源：同樣的提示不帶圖再送一次，紀錄上沒有隨附圖片
            f.Ai.RejectImages = true;
            await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "再看一次" });
            await f.IdleAsync(id);
            var last = await f.DbAsync(db => db.PromptLogs.Where(l => l.StageId == id && l.Purpose == PromptPurpose.Role).OrderByDescending(l => l.Id).FirstAsync());
            Assert.Null(last.Error);
            Assert.Null(last.ImageIds);
        }
        finally
        {
            f.Ai.RejectImages = false;
            await SupportsImages(false);
        }
    }

    [Fact]
    public void 洩漏檢查_送了沒給他看的圖()
    {
        var s = new RoleStage.Server.Engine.StageSnapshot
        {
            Roles = [new(1, "甲", [], "#000", "default", "", "", "", "", "", false), new(2, "乙", [], "#000", "default", "", "", "", "", "", false)],
            Docs = [new("只給甲", "", false, [1], [9])],
        };
        Assert.Empty(RoleStage.Server.Engine.LeakCheck.Find("x", 1, s, [9]));
        Assert.Contains("沒給他看的圖片", RoleStage.Server.Engine.LeakCheck.Find("x", 2, s, [9]));
    }

    [Fact]
    public async Task 完整備份帶著附圖_匯回來還在()
    {
        await SupportsImages(false);
        var (c, id, a, _, _) = await StageAsync();
        var img = (await c.PostJson($"/api/stages/{id}/images", new { data = Png }))["id"]!.GetValue<long>();
        f.Ai.Respond = _ => FakeAi.Silent();
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "圖", imageIds = new[] { img } });
        await f.IdleAsync(id);
        var json = await c.GetStringAsync($"/api/stages/{id}/host/export/backup");
        var j = JsonNode.Parse(json)!;
        Assert.Equal(2, j["images"]!.AsObject().Count);
        Assert.StartsWith("data:image/png;base64,", j["images"]!["i" + img]!.GetValue<string>());
        var md = await c.GetStringAsync($"/api/stages/{id}/host/export/markdown?docs=true");
        Assert.Contains("圖\n\n（附 1 張圖）", md);
        Assert.Contains("（附 1 張圖）", md[md.IndexOf("### 內部截圖", StringComparison.Ordinal)..]);

        var web = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(web);
        await Html.PostFileAsync(web, "/stages", "/stages?handler=import", "file", "b.json", json);
        var copy = await f.DbAsync(db => db.Stages.Include(s => s.Documents).OrderByDescending(s => s.Id).FirstAsync(s => s.Name == "設計審查"));
        Assert.NotEqual(id, copy.Id);
        Assert.Single(ImageIdList.Parse(copy.Documents.Single().ImageIds));
        var m = await f.DbAsync(db => db.StageMessages.SingleAsync(x => x.StageId == copy.Id && x.Text == "圖"));
        var nid = ImageIdList.Parse(m.ImageIds).Single();
        Assert.Equal(copy.Id, await f.DbAsync(db => db.StageImages.Where(x => x.Id == nid).Select(x => x.StageId).SingleAsync()));
        // 刪除場次時附圖一起刪
        (await c.DeleteAsync($"/api/stages/{id}")).EnsureSuccessStatusCode();
        Assert.Equal(0, await f.DbAsync(db => db.StageImages.CountAsync(x => x.StageId == id)));
    }
}
