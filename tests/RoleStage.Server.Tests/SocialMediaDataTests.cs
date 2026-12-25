using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Tests;

/// <summary>
/// 社群貼文的圖片與影片（依設定與帳號開關決定要不要存、影片只存封面與網址、分析時帶上圖片），
/// 以及資料管理（保留期限與清理、資料庫大小與警示、備份）。帳號與內容都是虛構的。
/// </summary>
public class SocialMediaDataTests(TestFactory f) : IClassFixture<TestFactory>
{
    // 1×1 的 PNG
    private const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

    private async Task<(HttpClient C, int Cid)> ClientAsync()
    {
        var name = "Threads 圖片" + Guid.NewGuid().ToString("N")[..6];
        var c = await f.ClientAsync(name);
        return (c, await f.DbAsync(db => db.ApiClients.Where(x => x.Name == name).Select(x => x.Id).FirstAsync()));
    }

    private static async Task<JsonNode> Ingest(HttpClient c, string code, string author, int media, string text = "有圖的貼文")
    {
        var r = await c.PostAsJsonAsync("/api/social/ingest", new
        {
            platform = "threads", page = "feed", agent = "測試",
            posts = new[] { new { code, author, text, at = DateTime.UtcNow.ToString("o"), media } },
            notices = Array.Empty<object>(),
        });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    private static List<string> Wanted(JsonNode r) => r["mediaWanted"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();

    private async Task SetAsync(string key, string value)
    {
        using var scope = f.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppSettingsStore>().SetAsync(key, value);
    }

    [Fact]
    public async Task 圖片依設定與帳號開關決定要不要存_影片只存封面與網址_管理頁看得到()
    {
        var (c, cid) = await ClientAsync();
        await SetAsync(SettingKeys.MediaScope("threads"), "tracked");
        // 沒追蹤的帳號：不要圖片
        Assert.Empty(Wanted(await Ingest(c, "DXimg001", "lin.chiaying", 2)));
        var off = await c.PostAsJsonAsync("/api/social/media", new { platform = "threads", code = "DXimg001", index = 0, kind = "image", image = Png });
        Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);

        // 追蹤之後：要；送了一張還差一張；兩張都送了就不再要
        await c.PostJson("/api/social/account", new { platform = "threads", handle = "lin.chiaying", tracked = true });
        Assert.Equal(["DXimg001"], Wanted(await Ingest(c, "DXimg001", "lin.chiaying", 2)));
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/social/media", new { platform = "threads", code = "DXimg001", index = 0, kind = "image", image = Png })).StatusCode);
        Assert.Equal(["DXimg001"], Wanted(await Ingest(c, "DXimg001", "lin.chiaying", 2)));
        await c.PostAsJsonAsync("/api/social/media", new { platform = "threads", code = "DXimg001", index = 1, kind = "video", image = Png, videoUrl = "https://video.example.invalid/clip.mp4" });
        Assert.Empty(Wanted(await Ingest(c, "DXimg001", "lin.chiaying", 2)));
        var video = await f.DbAsync(db => db.SocialMedia.SingleAsync(m => m.ClientId == cid && m.Index == 1));
        Assert.Equal((SocialMediaKind.Video, "https://video.example.invalid/clip.mp4", true), (video.Kind, video.VideoUrl, video.Data != null));
        // 影片沒有封面也可以只存網址；不合格的網址不存
        await Ingest(c, "DXvid002", "lin.chiaying", 1);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/social/media", new { platform = "threads", code = "DXvid002", index = 0, kind = "video", videoUrl = "https://video.example.invalid/2.mp4" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/social/media", new { platform = "threads", code = "DXvid002", index = 1, kind = "video", videoUrl = "javascript:alert(1)" })).StatusCode);

        // 帳號個別關掉；平台改成全部或不存
        await f.DbAsync(async db => { (await db.SocialAccounts.FirstAsync(a => a.ClientId == cid && a.HandleNorm == "lin.chiaying")).NoMedia = true; return await db.SaveChangesAsync(); });
        Assert.Empty(Wanted(await Ingest(c, "DXimg003", "lin.chiaying", 1)));
        await SetAsync(SettingKeys.MediaScope("threads"), "all");
        Assert.Equal(["DXimg004"], Wanted(await Ingest(c, "DXimg004", "chen.mingde", 1)));
        await SetAsync(SettingKeys.MediaScope("threads"), "none");
        Assert.Empty(Wanted(await Ingest(c, "DXimg005", "chen.mingde", 1)));
        await SetAsync(SettingKeys.MediaScope("threads"), "tracked");

        // 管理頁：貼文旁邊有圖片與影片網址，圖片拿得到
        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var page = await b.GetStringAsync("/platforms/threads?clientId=" + cid + "&who=all");
        var id = await f.DbAsync(db => db.SocialMedia.Where(m => m.ClientId == cid && m.Index == 0 && m.PostCode == "DXimg001").Select(m => m.Id).FirstAsync());
        Assert.Contains("handler=media&amp;id=" + id, page);
        Assert.Contains("https://video.example.invalid/clip.mp4", page);
        var img = await b.GetAsync("/platforms/threads?handler=media&id=" + id);
        Assert.Equal("image/png", img.Content.Headers.ContentType!.MediaType);
        // 帳號分頁的「存圖片」開關
        var acc = await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == cid && a.HandleNorm == "lin.chiaying").Select(a => a.Id).FirstAsync());
        await Html.PostFormAsync(b, "/platforms/threads?clientId=" + cid + "&tab=accounts", "/platforms/threads?handler=account", new Dictionary<string, string>
            { ["clientId"] = cid.ToString(), ["id"] = acc.ToString(), ["tracked"] = "true", ["media"] = "true" });
        Assert.False(await f.DbAsync(db => db.SocialAccounts.Where(a => a.Id == acc).Select(a => a.NoMedia).FirstAsync()));
    }

    [Fact]
    public async Task 大頭貼_沒有或超過一週才要_管理頁顯示()
    {
        var (c, cid) = await ClientAsync();
        var r = await Ingest(c, "DXav0001", "lin.chiaying", 0);
        Assert.Contains("lin.chiaying", r["avatarWanted"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/social/avatar", new { platform = "threads", handle = "lin.chiaying", image = Png })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/social/avatar", new { platform = "threads", handle = "lin.chiaying", image = "不是圖片" })).StatusCode);
        Assert.Empty((await Ingest(c, "DXav0001", "lin.chiaying", 0))["avatarWanted"]!.AsArray());
        await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == cid).ExecuteUpdateAsync(u => u.SetProperty(a => a.AvatarAt, DateTime.UtcNow.AddDays(-8))));
        Assert.NotEmpty((await Ingest(c, "DXav0001", "lin.chiaying", 0))["avatarWanted"]!.AsArray());

        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var id = await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == cid && a.HandleNorm == "lin.chiaying").Select(a => a.Id).FirstAsync());
        var page = await b.GetStringAsync("/platforms/threads?clientId=" + cid + "&tab=accounts");
        Assert.Contains("handler=avatar&amp;id=" + id, page);
        Assert.Contains("不會在 Threads 上追蹤對方", page);
        Assert.Equal("image/png", (await b.GetAsync("/platforms/threads?handler=avatar&id=" + id)).Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task 帳號名單_記下帳號與名字_一次設成追蹤()
    {
        var (c, cid) = await ClientAsync();
        var r = await c.PostAsJsonAsync("/api/social/ingest", new
        {
            platform = "threads", page = "profile", agent = "測試", posts = Array.Empty<object>(), notices = Array.Empty<object>(),
            people = new[] { new { handle = "zhao.minghui", name = "趙明輝" }, new { handle = "sun.liting", name = "孫麗婷" }, new { handle = "不合格 帳號", name = "x" } },
        });
        var j = (await r.Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.Equal(["sun.liting", "zhao.minghui"], j["avatarWanted"]!.AsArray().Select(x => x!.GetValue<string>()).Order());
        Assert.Equal("趙明輝", await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == cid && a.HandleNorm == "zhao.minghui").Select(a => a.DisplayName).FirstAsync()));
        Assert.Equal(0, await f.DbAsync(db => db.SocialAccounts.CountAsync(a => a.ClientId == cid && a.Tracked)));

        var n = await (await c.PostAsJsonAsync("/api/social/track-many", new { platform = "threads", handles = new[] { "zhao.minghui", "sun.liting", "@new.person" } })).Content.ReadFromJsonAsync<int>();
        Assert.Equal(3, n);
        Assert.Equal(3, await f.DbAsync(db => db.SocialAccounts.CountAsync(a => a.ClientId == cid && a.Tracked)));
        Assert.Equal(0, await (await c.PostAsJsonAsync("/api/social/track-many", new { platform = "threads", handles = new[] { "zhao.minghui" } })).Content.ReadFromJsonAsync<int>());
    }

    [Fact]
    public async Task X_同一套功能_網址與字數依平台()
    {
        var (c, cid) = await ClientAsync();
        var r = await c.PostAsJsonAsync("/api/social/ingest", new
        {
            platform = "x", page = "feed", agent = "測試", notices = Array.Empty<object>(),
            posts = new[] { new { code = "1872345678901234567", author = "chen_wei_dev", name = "陳偉（虛構）", text = "週末把舊筆電裝成家用伺服器", at = DateTime.UtcNow.ToString("o"), media = 0 } },
        });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        Assert.Equal("陳偉（虛構）", await f.DbAsync(db => db.SocialAccounts.Where(a => a.ClientId == cid && a.Platform == "x").Select(a => a.DisplayName).FirstAsync()));
        // Threads 那邊看不到 X 的資料
        Assert.False(await f.DbAsync(db => db.SocialPosts.AnyAsync(p => p.ClientId == cid && p.Platform == "threads")));

        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var page = await b.GetStringAsync("/platforms/x?clientId=" + cid + "&who=all");
        Assert.Contains("https://x.com/chen_wei_dev/status/1872345678901234567", page);
        Assert.Contains("href=\"https://x.com/chen_wei_dev\"", page);
        Assert.Contains("href=\"/platforms/x\"", await b.GetStringAsync("/platforms"));

        // 預演：X 的字數上限
        var role = await f.AddRoleAsync("小明分身" + Guid.NewGuid().ToString("N")[..4]);
        string? prompt = null;
        f.Ai.Respond = p => { if (p.StartsWith("你要扮演下面這個角色", StringComparison.Ordinal)) prompt = p; return new string('字', 300); };
        using var scope = f.Services.CreateScope();
        var d = await scope.ServiceProvider.GetRequiredService<RoleStage.Server.Social.SocialService>().RehearseAsync(cid, "x", role.Id, null, null, default);
        Assert.Contains("在 X 上自己發一篇新的貼文", prompt);
        Assert.Contains("140 字以內", prompt);
        Assert.Equal(140, d.Text.Length);
    }

    [Fact]
    public async Task 趨勢分析與預演回覆帶上存下的圖片_來源沒勾看得懂圖片時不帶()
    {
        var (c, cid) = await ClientAsync();
        await SetAsync(SettingKeys.MediaScope("threads"), "all");
        await Ingest(c, "DXtrimg1", "huang.zhiwei", 1, "新手機開箱（虛構）");
        await c.PostAsJsonAsync("/api/social/media", new { platform = "threads", code = "DXtrimg1", index = 0, kind = "image", image = Png });
        var role = await f.AddRoleAsync("小明分身" + Guid.NewGuid().ToString("N")[..4]);
        f.Ai.Respond = p => p.StartsWith("你是社群觀察助理", StringComparison.Ordinal) ? "話題：開箱" : "看起來不錯";
        using var scope = f.Services.CreateScope();
        var social = scope.ServiceProvider.GetRequiredService<RoleStage.Server.Social.SocialService>();

        // 來源沒勾「模型看得懂圖片」：不帶
        await f.DbAsync(async db => { (await db.AiProviders.FirstAsync()).SupportsImages = false; return await db.SaveChangesAsync(); });
        while (f.Ai.Calls.TryDequeue(out _)) { }
        await social.AnalyzeTrendAsync(cid, "threads", 7, default);
        Assert.Contains(f.Ai.Calls, x => x.Prompt.StartsWith("你是社群觀察助理", StringComparison.Ordinal) && x.Images == 0 && !x.Prompt.Contains("【隨附的圖片】"));

        await f.DbAsync(async db => { (await db.AiProviders.FirstAsync()).SupportsImages = true; return await db.SaveChangesAsync(); });
        while (f.Ai.Calls.TryDequeue(out _)) { }
        var t = await social.AnalyzeTrendAsync(cid, "threads", 7, default);
        var call = f.Ai.Calls.Single(x => x.Prompt.StartsWith("你是社群觀察助理", StringComparison.Ordinal));
        Assert.Equal(1, call.Images);
        Assert.Contains("【隨附的圖片】（依順序）\n圖 1：@huang.zhiwei 的貼文（", call.Prompt);
        Assert.Contains("（隨附 1 張圖）", await f.DbAsync(db => db.PromptLogs.Where(l => l.Id == t.LogId).Select(l => l.Summary!).FirstAsync()));

        while (f.Ai.Calls.TryDequeue(out _)) { }
        await social.RehearseAsync(cid, "threads", role.Id, null, "DXtrimg1", default);
        Assert.Equal(1, f.Ai.Calls.Single().Images);

        // 來源拒絕圖片：不帶圖再送一次
        f.Ai.RejectImages = true;
        try
        {
            var d = await social.RehearseAsync(cid, "threads", role.Id, null, "DXtrimg1", default);
            Assert.Equal("看起來不錯", d.Text);
            Assert.Contains("來源不接受圖片", await f.DbAsync(db => db.PromptLogs.Where(l => l.Id == d.LogId).Select(l => l.Summary!).FirstAsync()));
        }
        finally { f.Ai.RejectImages = false; }
    }

    [Fact]
    public async Task 保留期限清理_資料庫大小與警示_備份()
    {
        var (c, cid) = await ClientAsync();
        await Ingest(c, "DXold001", "wang.yuting", 0, "很久以前看過");
        await Ingest(c, "DXold002", "lin.chiaying", 1, "追蹤的人很久以前的貼文");
        await c.PostJson("/api/social/account", new { platform = "threads", handle = "lin.chiaying", tracked = true });
        await SetAsync(SettingKeys.MediaScope("threads"), "tracked");
        await c.PostAsJsonAsync("/api/social/media", new { platform = "threads", code = "DXold002", index = 0, kind = "image", image = Png });
        await f.DbAsync(db => db.SocialPosts.Where(p => p.ClientId == cid).ExecuteUpdateAsync(u => u.SetProperty(p => p.LastSeenAt, DateTime.UtcNow.AddDays(-90)).SetProperty(p => p.PostedAt, DateTime.UtcNow.AddDays(-90))));

        var b = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await Html.LoginAsync(b);
        var page = await b.GetStringAsync("/data");
        Assert.Contains("資料庫用量", page);
        Assert.Contains("社群貼文", page);

        // 預設：沒追蹤的 60 天、追蹤的永久
        await Html.PostFormAsync(b, "/data", "/data?handler=retention", new Dictionary<string, string> { ["days[social-posts]"] = "60", ["days[social-tracked-posts]"] = "0", ["act"] = "clean" });
        Assert.False(await f.DbAsync(db => db.SocialPosts.AnyAsync(p => p.ClientId == cid && p.Code == "DXold001")));
        Assert.True(await f.DbAsync(db => db.SocialPosts.AnyAsync(p => p.ClientId == cid && p.Code == "DXold002")));
        Assert.Equal(1, await f.DbAsync(db => db.SocialMedia.CountAsync(m => m.ClientId == cid)));
        // 追蹤的也只留 30 天：貼文刪掉，它的圖片一起刪
        await Html.PostFormAsync(b, "/data", "/data?handler=retention", new Dictionary<string, string> { ["days[social-posts]"] = "60", ["days[social-tracked-posts]"] = "30", ["act"] = "clean" });
        Assert.False(await f.DbAsync(db => db.SocialPosts.AnyAsync(p => p.ClientId == cid)));
        Assert.Equal(0, await f.DbAsync(db => db.SocialMedia.CountAsync(m => m.ClientId == cid)));
        await Html.PostFormAsync(b, "/data", "/data?handler=retention", new Dictionary<string, string> { ["days[social-tracked-posts]"] = "0" });

        // 大小與警示
        using (var scope = f.Services.CreateScope())
        {
            var m = scope.ServiceProvider.GetRequiredService<DataMaintenance>();
            var size = await m.SizeAsync();
            Assert.True(size.UsedBytes > 0 && size.DataFileBytes >= size.UsedBytes);
            Assert.Contains(size.Tables, t => t.Name == "SocialPosts");
        }
        await Html.PostFormAsync(b, "/data", "/data?handler=warn", new Dictionary<string, string> { ["warnMb"] = "1" });
        Assert.Contains("超過你設定的警示門檻", await b.GetStringAsync("/platforms"));
        await Html.PostFormAsync(b, "/data", "/data?handler=warn", new Dictionary<string, string> { ["warnMb"] = DataMaintenance.DefaultWarnMb.ToString() });

        // 備份：相對路徑不行；完整路徑寫得出 .bak（資料夾在 SQL Server 那台：測試時是容器裡的 /tmp）
        await Html.PostFormAsync(b, "/data", "/data?handler=backup", new Dictionary<string, string> { ["folder"] = "相對路徑", ["keep"] = "3", ["act"] = "now" });
        Assert.Contains("完整的路徑", await b.GetStringAsync("/data"));
        var folder = "/tmp/rs-backup-" + Guid.NewGuid().ToString("N")[..6];
        var r = await Html.PostFormAsync(b, "/data", "/data?handler=backup", new Dictionary<string, string> { ["folder"] = folder, ["keep"] = "3", ["daily"] = "true", ["act"] = "now" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var last = await f.DbAsync(db => db.AppSettings.Where(s => s.Key == SettingKeys.BackupLast).Select(s => s.Value).FirstAsync());
        Assert.Contains(folder + "/RoleStage-", last);
        Assert.EndsWith(".bak", last);
        Assert.Contains("上次備份", await b.GetStringAsync("/data"));
        using (var scope = f.Services.CreateScope())
            Assert.False(await scope.ServiceProvider.GetRequiredService<DataMaintenance>().DailyDueAsync()); // 剛備份過
    }
}
