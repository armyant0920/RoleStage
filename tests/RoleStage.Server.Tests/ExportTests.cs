using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Tests;

/// <summary>匯出對話（Markdown）、完整備份與匯入（和成品互通）、另存成新場次、場次清單的批次操作。</summary>
public class ExportTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string Brief = "私下交代：一定要拿到承諾", Thought = "心裡想：經理好像被說動了";

    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private async Task<(HttpClient C, int Id, Role A, Role B)> StageAsync(string name = "採購會議")
    {
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4], persona: "後端工程師");
        var b = await f.AddRoleAsync("美玲" + Guid.NewGuid().ToString("N")[..4], persona: "財務");
        var c = await f.ClientAsync(hostAccess: true);
        var s = await c.PostJson("/api/stages", new
        {
            name, topic = "決定先買哪一批伺服器", roleIds = new[] { a.Id, b.Id }, quietSeconds = 0, maxTurns = 1,
            humans = new[] { new { externalId = "u1", name = "王經理", identity = "部門主管" } },
        });
        var id = s["id"]!.GetValue<int>();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{a.Id}", new { brief = Brief })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/documents", new[] { new { title = "報價單", text = "資料庫主機 120 萬", visibleToAll = false, visibleRoleIds = new[] { a.Id } } })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/settings", new { goal = "決定先買哪一批", limitMinutes = 30 })).EnsureSuccessStatusCode();
        f.Ai.Respond = p => FakeAi.For(p, a.Name) ? FakeAi.Reply(["資料庫要先買"], urgency: 8, thought: Thought, selfCheck: new { progress = 40, view = "主管還沒答應", need = "承諾" }) : FakeAi.Silent();
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "王經理" }, text = "大家說說看法", externalId = "m1" });
        await f.IdleAsync(id);
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "王經理" }, text = "我說錯了收回", externalId = "m2" });
        await f.IdleAsync(id);
        (await c.PostAsync($"/api/stages/{id}/messages/m2/retract", null)).EnsureSuccessStatusCode();
        return (c, id, a, b);
    }

    [Fact]
    public async Task 匯出對話_預設只有公開內容_勾選才有私密內容()
    {
        var (c, id, a, _) = await StageAsync();
        var pub = await c.GetStringAsync($"/api/stages/{id}/host/export/markdown");
        Assert.StartsWith("# 採購會議\n\n- 狀態：進行中\n- 時間：", pub);
        Assert.Contains("- 真人：王經理（部門主管）", pub);
        Assert.Contains("## 場景說明\n\n決定先買哪一批伺服器", pub);
        Assert.Contains("**王經理**　", pub);
        Assert.Contains("資料庫要先買", pub);
        Assert.Contains("王經理 收回了一則訊息*", pub);
        foreach (var secret in new[] { Brief, Thought, "資料庫主機 120 萬", "我說錯了收回", "決定先買哪一批\n", "主管還沒答應" }) Assert.DoesNotContain(secret, pub);

        var all = await c.GetStringAsync($"/api/stages/{id}/host/export/markdown?sys=true&thoughts=true&briefs=true&docs=true&retracted=true");
        Assert.Contains("## 私下交代\n\n### " + a.Name + "\n\n" + Brief, all);
        Assert.Contains("## 角色自評", all);
        Assert.Contains("40%：主管還沒答應（還缺：承諾）", all);
        Assert.Contains("## 檢查目標\n\n決定先買哪一批", all);
        Assert.Contains("### 報價單\n\n資料庫主機 120 萬", all);
        Assert.Contains("> （" + a.Name + " 心裡想）" + Thought, all);
        Assert.Contains("（原文：我說錯了收回）", all);

        // 一般用戶端拿不到
        var plain = await f.ClientAsync("一般");
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync($"/api/stages/{id}/host/export/markdown")).StatusCode);
    }

    [Fact]
    public async Task 完整備份可以匯回來_內容一樣()
    {
        var (c, id, a, b) = await StageAsync("備份測試");
        var json = await c.GetStringAsync($"/api/stages/{id}/host/export/backup");
        var j = JsonNode.Parse(json)!;
        Assert.Equal("multi-role-chat", j["format"]!.GetValue<string>());
        var room = j["rooms"]![0]!;
        Assert.Equal("王經理", room["hostName"]!.GetValue<string>());
        Assert.Equal(Brief, room["briefs"]![a.Key]!.GetValue<string>());
        Assert.Contains(room["messages"]!.AsArray(), m => m!["who"]!.GetValue<string>() == "user" && m["retracted"] != null);

        var b2 = Browser();
        await Html.LoginAsync(b2);
        var r = await Html.PostFileAsync(b2, "/stages", "/stages?handler=import", "file", "backup.json", json);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var copy = await f.DbAsync(db => db.Stages.Include(s => s.Roles).Include(s => s.Humans).Include(s => s.Documents).Where(s => s.Name == "備份測試" && s.Id != id).SingleAsync());
        var orig = await f.DbAsync(db => db.Stages.Include(s => s.Roles).Include(s => s.Humans).Include(s => s.Documents).SingleAsync(s => s.Id == id));
        Assert.Equal((orig.Topic, orig.Goal, orig.LimitMinutes, orig.MaxTurns), (copy.Topic, copy.Goal, copy.LimitMinutes, copy.MaxTurns));
        Assert.Equal(orig.Roles.OrderBy(x => x.Position).Select(x => (x.RoleId, x.Brief)), copy.Roles.OrderBy(x => x.Position).Select(x => (x.RoleId, x.Brief)));
        Assert.Equal([("u1", "王經理", "部門主管")], copy.Humans.Select(h => (h.ExternalId, h.Name, h.Identity)));
        Assert.Equal([a.Id], copy.Documents.Single().VisibleRoleIdList());
        var m1 = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id).OrderBy(m => m.Seq).Select(m => new { m.Kind, m.Text, m.HostOnly, R = m.RetractedAt != null, m.RetractSeenBy, m.RoleId }).ToListAsync());
        var m2 = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == copy.Id).OrderBy(m => m.Seq).Select(m => new { m.Kind, m.Text, m.HostOnly, R = m.RetractedAt != null, m.RetractSeenBy, m.RoleId }).ToListAsync());
        Assert.Equal(m1, m2);
        Assert.Equal(await f.DbAsync(db => db.Thoughts.Where(t => t.StageId == id).Select(t => t.Text).ToListAsync()), await f.DbAsync(db => db.Thoughts.Where(t => t.StageId == copy.Id).Select(t => t.Text).ToListAsync()));
        Assert.Equal(1, await f.DbAsync(db => db.SelfChecks.CountAsync(t => t.StageId == copy.Id)));
    }

    [Fact]
    public async Task 匯入成品的備份_角色可以用名稱指定_找不到的回報()
    {
        var name = "林組長" + Guid.NewGuid().ToString("N")[..4];
        var role = await f.AddRoleAsync(name, aliases: ["組長" + name[^4..]]);
        // 成品格式（虛構內容）：角色用名稱與別名指定；使用者與出題者
        var json = new JsonObject
        {
            ["format"] = "multi-role-chat", ["version"] = 1, ["roles"] = new JsonArray(),
            ["rooms"] = new JsonArray(new JsonObject
            {
                ["id"] = "x1", ["name"] = "成品的聊天室", ["topic"] = "面試", ["status"] = "ended", ["hostName"] = "小陳", ["hostAs"] = "應徵者", ["ownerName"] = "面試官",
                ["roleIds"] = new JsonArray(name.ToLowerInvariant(), "不存在的人"), ["briefs"] = new JsonObject { ["組長" + name[^4..]] = "多問技術細節" },
                ["messages"] = new JsonArray(
                    new JsonObject { ["id"] = "a", ["t"] = 1766192400000, ["who"] = "user", ["text"] = "大家好" },
                    new JsonObject { ["id"] = "b", ["t"] = 1766192460000, ["who"] = name, ["name"] = name, ["text"] = "請自我介紹" },
                    new JsonObject { ["id"] = "c", ["t"] = 1766192520000, ["who"] = "owner", ["text"] = "我補充一下" },
                    new JsonObject { ["id"] = "d", ["t"] = 1766192580000, ["who"] = "sys", ["narr"] = true, ["text"] = "窗外下起雨" }),
                ["thoughts"] = new JsonArray(new JsonObject { ["roleId"] = name, ["text"] = "這個人有點緊張", ["after"] = "b", ["t"] = 1766192470000 }),
            }),
        }.ToJsonString();
        var b = Browser();
        await Html.LoginAsync(b);
        var r = await Html.PostFileAsync(b, "/stages", "/stages?handler=import", "file", "artifact.json", json);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var page = await b.GetStringAsync("/stages");
        Assert.Contains("角色庫和檔案裡都找不到：不存在的人", page);
        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).Include(x => x.Humans).OrderByDescending(x => x.Id).FirstAsync(x => x.Name == "成品的聊天室"));
        Assert.Equal(StageStatus.Ended, s.Status);
        Assert.Equal([(role.Id, "多問技術細節")], s.Roles.Select(x => (x.RoleId, x.Brief)));
        Assert.Equal([("host", "小陳", "應徵者"), ("owner", "面試官", "")], s.Humans.OrderBy(h => h.Id).Select(h => (h.ExternalId, h.Name, h.Identity)));
        var msgs = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == s.Id).OrderBy(m => m.Seq).ToListAsync());
        Assert.Equal([MessageKind.Human, MessageKind.Role, MessageKind.Human, MessageKind.Narration], msgs.Select(m => m.Kind));
        Assert.Equal(role.Id, msgs[1].RoleId);
        Assert.Equal("面試官", msgs[2].SpeakerName);
        var th = await f.DbAsync(db => db.Thoughts.SingleAsync(t => t.StageId == s.Id));
        Assert.Equal(msgs[1].Id, th.AfterMessageId);
    }

    [Fact]
    public async Task 另存成新場次_帶設定不帶對話()
    {
        var (c, id, a, _) = await StageAsync("原本的場次");
        var r = await c.PostJson($"/api/stages/{id}/host/clone", new { });
        Assert.Equal("原本的場次（副本）", r["name"]!.GetValue<string>());
        var nid = r["id"]!.GetValue<int>();
        var s = await f.DbAsync(db => db.Stages.Include(x => x.Roles).Include(x => x.Documents).Include(x => x.Humans).SingleAsync(x => x.Id == nid));
        Assert.Equal(Brief, s.Roles.Single(x => x.RoleId == a.Id).Brief);
        Assert.Single(s.Documents);
        Assert.Single(s.Humans);
        Assert.Equal("決定先買哪一批", s.Goal);
        Assert.Equal(0, await f.DbAsync(db => db.StageMessages.CountAsync(m => m.StageId == nid)));
        // 用戶端建立的場次另存後仍屬於同一個用戶端
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/api/stages/{nid}")).StatusCode);
    }

    [Fact]
    public async Task 場次清單_搜尋_封存_批次匯出與刪除()
    {
        var (_, id1, _, _) = await StageAsync("清單甲" + Guid.NewGuid().ToString("N")[..4]);
        var (_, id2, _, _) = await StageAsync("清單乙" + Guid.NewGuid().ToString("N")[..4]);
        var b = Browser();
        await Html.LoginAsync(b);
        var name1 = await f.DbAsync(db => db.Stages.Where(s => s.Id == id1).Select(s => s.Name).SingleAsync());
        var found = await b.GetStringAsync("/stages?q=" + Uri.EscapeDataString(name1));
        Assert.Contains("/host/" + id1 + "\"", found);
        Assert.DoesNotContain("/host/" + id2 + "\"", found);

        var zip = await Html.PostFormAsync(b, "/stages", "/stages?handler=batch", new() { ["ids"] = id1.ToString(), ["act"] = "markdown" });
        Assert.Equal("text/markdown", zip.Content.Headers.ContentType!.MediaType);
        var form = new List<KeyValuePair<string, string>> { new("ids", id1.ToString()), new("ids", id2.ToString()), new("act", "markdown") };
        var two = await Html.PostFormListAsync(b, "/stages", "/stages?handler=batch", form);
        Assert.Equal("application/zip", two.Content.Headers.ContentType!.MediaType);

        // 標籤：批次加上、移除；清單看得到、搜尋找得到
        await Html.PostFormListAsync(b, "/stages", "/stages?handler=batch", [new("ids", id1.ToString()), new("ids", id2.ToString()), new("act", "addtag"), new("tag", "客戶訪談")]);
        await Html.PostFormListAsync(b, "/stages", "/stages?handler=batch", [new("ids", id2.ToString()), new("act", "removetag"), new("tag", "客戶訪談")]);
        Assert.Equal(("客戶訪談", ""), await f.DbAsync(async db => ((await db.Stages.SingleAsync(x => x.Id == id1)).Tags, (await db.Stages.SingleAsync(x => x.Id == id2)).Tags)));
        var list = await b.GetStringAsync("/stages");
        Assert.Contains("data-lt-tag=\"客戶訪談\"", list);
        Assert.Contains("data-lt-f=\"source\"", list);
        var byTag = await b.GetStringAsync("/stages?q=" + Uri.EscapeDataString("客戶訪談"));
        Assert.Contains("/host/" + id1 + "\"", byTag);
        Assert.DoesNotContain("/host/" + id2 + "\"", byTag);

        await Html.PostFormListAsync(b, "/stages", "/stages?handler=batch", [new("ids", id1.ToString()), new("act", "archive")]);
        Assert.DoesNotContain("/host/" + id1 + "\"", await b.GetStringAsync("/stages"));
        Assert.Contains("/host/" + id1 + "\"", await b.GetStringAsync("/stages?show=archived"));

        await Html.PostFormListAsync(b, "/stages", "/stages?handler=batch", [new("ids", id1.ToString()), new("ids", id2.ToString()), new("act", "delete")]);
        Assert.Equal(0, await f.DbAsync(db => db.Stages.CountAsync(s => s.Id == id1 || s.Id == id2)));
    }

    [Fact]
    public async Task 備份全部_含封存與代答的對話_匯入後成為一般場次()
    {
        var tag = Guid.NewGuid().ToString("N")[..4];
        var (_, id1, a, _) = await StageAsync("全部備份甲" + tag);
        var (_, id2, _, _) = await StageAsync("全部備份乙" + tag);
        await f.DbAsync(async db =>
        {
            (await db.Stages.SingleAsync(x => x.Id == id1)).Archived = true;
            (await db.Stages.SingleAsync(x => x.Id == id2)).Channel = StageChannel.Relay;
            (await db.Roles.SingleAsync(r => r.Id == a.Id)).Memory = "記得上次的報價是" + tag;
            return await db.SaveChangesAsync();
        });
        var b = Browser();
        await Html.LoginAsync(b);
        Assert.Contains("備份全部（JSON）", await b.GetStringAsync("/stages"));
        var r = await Html.PostFormAsync(b, "/stages", "/stages?handler=backupall", []);
        Assert.Equal("application/json", r.Content.Headers.ContentType!.MediaType);
        var json = await r.Content.ReadAsStringAsync();
        var j = JsonNode.Parse(json)!;
        var rooms = j["rooms"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("全部備份甲" + tag, rooms);
        Assert.Contains("全部備份乙" + tag, rooms);
        Assert.Contains(j["roles"]!.AsArray(), x => x!["memory"]?.GetValue<string>() == "記得上次的報價是" + tag);

        // 匯入（這裡匯回同一台）：代答的對話成為一般場次，封存照舊
        Assert.Equal(HttpStatusCode.Redirect, (await Html.PostFileAsync(b, "/stages", "/stages?handler=import", "file", "all.json", json)).StatusCode);
        var copies = await f.DbAsync(db => db.Stages.Where(x => (x.Name == "全部備份甲" + tag || x.Name == "全部備份乙" + tag) && x.Id != id1 && x.Id != id2).ToListAsync());
        Assert.Equal(2, copies.Count);
        Assert.All(copies, x => Assert.Equal(StageChannel.None, x.Channel));
        Assert.True(copies.Single(x => x.Name == "全部備份甲" + tag).Archived);
        var copy2 = copies.Single(x => x.Name == "全部備份乙" + tag).Id;
        Assert.Equal(await f.DbAsync(db => db.StageMessages.CountAsync(m => m.StageId == id2)), await f.DbAsync(db => db.StageMessages.CountAsync(m => m.StageId == copy2)));
    }

    [Fact]
    public async Task 單向同步_再次匯入同一台的備份會更新之前匯入的場次()
    {
        var tag = Guid.NewGuid().ToString("N")[..4];
        var (c, id, a, _) = await StageAsync("同步來源" + tag);
        var b = Browser();
        await Html.LoginAsync(b);
        // 模擬另一台：把備份的來源識別碼換掉
        var other = "other" + Guid.NewGuid().ToString("N");
        async Task<string> ExportAsOther()
        {
            var json = await (await Html.PostFormAsync(b, "/stages", "/stages?handler=backupall", [])).Content.ReadAsStringAsync();
            var j = JsonNode.Parse(json)!.AsObject();
            Assert.False(string.IsNullOrEmpty(j["rsSource"]?.GetValue<string>()));
            j["rsSource"] = other;
            // 只留這次測試的場次，免得匯入其他測試的資料
            var rooms = new JsonArray(j["rooms"]!.AsArray().Where(x => x!["id"]!.GetValue<string>() == "rs" + id).Select(x => x!.DeepClone()).ToArray());
            j["rooms"] = rooms;
            return j.ToJsonString();
        }
        async Task<string> Import(string json)
        {
            var r = await Html.PostFileAsync(b, "/stages", "/stages?handler=import", "file", "all.json", json);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            return r.Headers.Location!.OriginalString;
        }
        Task<List<Stage>> Copies() => f.DbAsync(db => db.Stages.Where(x => x.Name == "同步來源" + tag && x.Id != id).ToListAsync());

        var first = await ExportAsOther();
        await Import(first);
        var c1 = Assert.Single(await Copies());
        Assert.Equal(other + ":rs" + id, c1.ImportRef);
        // 接收的這台加的標籤
        await f.DbAsync(async db => { (await db.Stages.SingleAsync(x => x.Id == c1.Id)).Tags = "接收端加的"; return await db.SaveChangesAsync(); });

        // 再匯入一次，沒有變：不動
        await Import(first);
        Assert.Equal(c1.Id, Assert.Single(await Copies()).Id);

        // 來源那一場多了一則：換成新的內容，標籤保留，不會多一份
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "王經理" }, text = "補充一下交期" + tag, externalId = "m-sync" });
        await f.IdleAsync(id);
        await Import(await ExportAsOther());
        var c2 = Assert.Single(await Copies());
        Assert.NotEqual(c1.Id, c2.Id);
        Assert.Equal("接收端加的", c2.Tags);
        Assert.True(await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.StageId == c2.Id && m.Text == "補充一下交期" + tag)));
        Assert.False(await f.DbAsync(db => db.Stages.AnyAsync(x => x.Id == c1.Id)));
        Assert.Contains("更新之前匯入過的 1 場", await b.GetStringAsync("/stages"));

        // 自己這一台的備份匯回自己：照舊另建一份（不當成同步）
        var own = await (await Html.PostFormAsync(b, "/stages", "/stages?handler=backupall", [])).Content.ReadAsStringAsync();
        var oj = JsonNode.Parse(own)!.AsObject();
        oj["rooms"] = new JsonArray(oj["rooms"]!.AsArray().Where(x => x!["name"]!.GetValue<string>() == "同步來源" + tag && x["id"]!.GetValue<string>() == "rs" + id).Select(x => x!.DeepClone()).ToArray());
        await Import(oj.ToJsonString());
        Assert.Equal(2, (await Copies()).Count);
        Assert.Contains(await Copies(), x => x.ImportRef == null);
    }
}
