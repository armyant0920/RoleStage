using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Tests;

/// <summary>角色庫的管理：刪除角色（私密內容一起刪、已發的訊息保留）、標籤（比照 ChatNow 的規則）、批次操作、匯出入帶標籤、標籤不進提示。</summary>
public class RoleManageTests(TestFactory f) : IClassFixture<TestFactory>
{
    private HttpClient Browser() => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    private static string U() => Guid.NewGuid().ToString("N")[..6];

    private async Task<T> WithAsync<T>(Func<IServiceProvider, Task<T>> fn)
    {
        using var scope = f.Services.CreateScope();
        return await fn(scope.ServiceProvider);
    }

    [Fact]
    public async Task 標籤規則和ChatNow相同()
    {
        await f.DbAsync(async db => { await db.Tags.ExecuteDeleteAsync(); return 0; });
        await WithAsync<int>(async sp =>
        {
            var t = sp.GetRequiredService<TagService>();
            var a = await t.CreateAsync("  客戶 ", null, default);
            Assert.Equal(("客戶", "blue"), (a.Name, a.Color));
            Assert.Equal("green", (await t.CreateAsync("主管", null, default)).Color);
            Assert.Equal("red", (await t.CreateAsync("VIP", "red", default)).Color);
            Assert.Equal("tag_name_taken", (await Assert.ThrowsAsync<StageException>(() => t.CreateAsync("vip", null, default))).Code);
            Assert.Equal("tag_name_too_long", (await Assert.ThrowsAsync<StageException>(() => t.CreateAsync(new string('長', 21), null, default))).Code);
            Assert.Equal("tag_name_required", (await Assert.ThrowsAsync<StageException>(() => t.CreateAsync("  ", null, default))).Code);
            Assert.Equal("invalid_tag_color", (await Assert.ThrowsAsync<StageException>(() => t.CreateAsync("顏色錯", "#ff0000", default))).Code);
            Assert.Equal("tag_name_taken", (await Assert.ThrowsAsync<StageException>(() => t.UpdateAsync(a.Id, "主管", null, default))).Code);
            await t.UpdateAsync(a.Id, "大客戶", "teal", default);
            for (var i = 0; i < Tag.MaxCount - 3; i++) await t.CreateAsync("填滿" + i, null, default);
            Assert.Equal("tag_limit_reached", (await Assert.ThrowsAsync<StageException>(() => t.CreateAsync("第五十一個", null, default))).Code);

            // 刪除標籤只拿掉分類，角色不受影響
            var role = await f.AddRoleAsync("標籤對象" + U());
            await t.SetRoleTagsAsync(role.Id, [a.Id], default);
            await t.DeleteAsync(a.Id, default);
            Assert.True(await f.DbAsync(db => db.Roles.AnyAsync(r => r.Id == role.Id)));
            Assert.False(await f.DbAsync(db => db.RoleTags.AnyAsync(x => x.RoleId == role.Id)));
            return 0;
        });
        await f.DbAsync(async db => { await db.Tags.ExecuteDeleteAsync(); return 0; });
    }

    [Fact]
    public async Task 刪除角色_私密內容一起刪_已發的訊息保留_其他角色照常()
    {
        var gone = await f.AddRoleAsync("要刪的" + U(), persona: "要刪的人格", memory: "要刪的記憶");
        var stay = await f.AddRoleAsync("留下的" + U(), persona: "留下的人格");
        var c = await f.ClientAsync(hostAccess: true);
        var id = (await c.PostJson("/api/stages", new { name = "刪除測試", topic = "測試", roleIds = new[] { gone.Id, stay.Id }, humans = new[] { new { externalId = "u1", name = "小林" } } }))["id"]!.GetValue<int>();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/roles/{gone.Id}", new { brief = "要刪的私下交代" })).EnsureSuccessStatusCode();
        (await c.PutAsJsonAsync($"/api/stages/{id}/host/documents", new[] { new { title = "只給兩人", text = "資料", visibleToAll = false, visibleRoleIds = new[] { gone.Id, stay.Id } } })).EnsureSuccessStatusCode();
        f.Ai.Respond = p => FakeAi.For(p, gone.Name) ? FakeAi.Reply(["我是要被刪的角色說的話"], urgency: 9, thought: "要刪的內心獨白", selfCheck: new { progress = 10, view = "要刪的自評", need = "x" }) : FakeAi.Silent("留下的內心獨白");
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "開始" });
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.StageId == id && m.RoleId == gone.Id)), what: "要刪的角色發言");
        await f.IdleAsync(id);
        var now = DateTime.UtcNow;
        await f.DbAsync(async db =>
        {
            db.StageWhispers.Add(new StageWhisper { StageId = id, RoleId = gone.Id, Text = "要刪的耳語", CreatedAt = now });
            db.StageInvites.Add(new StageInvite { StageId = id, Kind = InviteKind.Observer, RoleId = gone.Id, Name = "觀察員", TokenHash = "h" + U(), CreatedAt = now });
            db.RoleVersions.Add(new RoleVersion { RoleId = gone.Id, Reason = "舊版", Persona = "舊人格", CreatedAt = now });
            return await db.SaveChangesAsync();
        });
        Assert.True(await f.DbAsync(db => db.PromptLogs.AnyAsync(p => p.RoleId == gone.Id)));
        Assert.True(await f.DbAsync(db => db.SelfChecks.AnyAsync(p => p.RoleId == gone.Id)));

        var b = Browser();
        await Html.LoginAsync(b);
        var r = await Html.PostFormListAsync(b, "/roles", "/roles?handler=delete", [new("ids", gone.Id.ToString()), new("back", "/roles?q=x")]);
        Assert.Equal("/roles?q=x", r.Headers.Location!.OriginalString);
        Assert.Contains("已刪除 1 個角色：" + gone.Name + "。他們已從 1 個場次中移除，已發過的訊息保留", await b.GetStringAsync("/roles"));

        await f.DbAsync(async db =>
        {
            Assert.False(await db.Roles.AnyAsync(x => x.Id == gone.Id));
            Assert.False(await db.StageRoles.AnyAsync(x => x.RoleId == gone.Id));
            foreach (var any in new[]
            {
                await db.Thoughts.AnyAsync(x => x.RoleId == gone.Id), await db.SelfChecks.AnyAsync(x => x.RoleId == gone.Id),
                await db.StageWhispers.AnyAsync(x => x.RoleId == gone.Id), await db.PromptLogs.AnyAsync(x => x.RoleId == gone.Id),
                await db.StageInvites.AnyAsync(x => x.RoleId == gone.Id), await db.RoleVersions.AnyAsync(x => x.RoleId == gone.Id),
            }) Assert.False(any);
            Assert.Equal([stay.Id], (await db.StageDocuments.SingleAsync(x => x.StageId == id)).VisibleRoleIdList());
            // 已發的訊息保留（名字照當時）；其他角色的內容不受影響
            Assert.Equal(gone.Name, (await db.StageMessages.SingleAsync(m => m.StageId == id && m.Text == "我是要被刪的角色說的話")).SpeakerName);
            Assert.True(await db.Thoughts.AnyAsync(x => x.RoleId == stay.Id));
            Assert.True(await db.StageMessages.AnyAsync(m => m.StageId == id && m.HostOnly && m.Text == gone.Name + " 已從角色庫刪除，離開了對話"));
            return 0;
        });

        // 場次照常：主持頁打得開，留下的角色接著聊，看得到被刪的角色說過的話
        Assert.Equal(HttpStatusCode.OK, (await b.GetAsync("/host/" + id)).StatusCode);
        f.Ai.Respond = _ => FakeAi.Reply(["我接著說"], urgency: 8);
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "繼續" });
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.StageId == id && m.RoleId == stay.Id && m.Text == "我接著說")), what: "留下的角色發言");
        await f.IdleAsync(id);
        var prompt = f.Ai.Prompts.Last(p => FakeAi.For(p, stay.Name));
        Assert.Contains("我是要被刪的角色說的話", prompt);
        Assert.DoesNotContain("要刪的人格", prompt);
        // 完整備份仍然匯出得了：被刪的角色說過的話保留，發言者標成已刪除
        var backup = await WithAsync(sp => sp.GetRequiredService<StageExport>().BackupAsync([id], default));
        Assert.Contains("我是要被刪的角色說的話", backup);
        Assert.Contains("deleted-" + gone.Id, backup);
        Assert.DoesNotContain("要刪的人格", backup);
    }

    [Fact]
    public async Task 編輯角色時貼標籤_新標籤不分大小寫沿用既有的()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var tagName = "Sales" + U();
        var existing = await WithAsync(sp => sp.GetRequiredService<TagService>().CreateAsync(tagName, "purple", default));
        var name = "貼標籤" + U();
        var r = await Html.PostFormListAsync(b, "/roles/edit", "/roles/edit", [new("Role.Name", name), new("Role.Tier", "default"), new("NewTags", tagName.ToLowerInvariant() + "，新標" + U()[..4])]);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var role = await f.DbAsync(db => db.Roles.Include(x => x.Tags).SingleAsync(x => x.Name == name));
        Assert.Equal(2, role.Tags.Count);
        Assert.Contains(existing.Id, role.Tags.Select(t => t.TagId));
        Assert.Equal(1, await f.DbAsync(db => db.Tags.CountAsync(t => t.NormalizedName == tagName.ToUpperInvariant())));

        // 取消勾選就拿掉
        r = await Html.PostFormListAsync(b, "/roles/edit/" + role.Id, "/roles/edit/" + role.Id, [new("Role.Name", name), new("Role.Tier", "default"), new("TagIds", existing.Id.ToString())]);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal([existing.Id], await f.DbAsync(db => db.RoleTags.Where(x => x.RoleId == role.Id).Select(x => x.TagId).ToListAsync()));
        var page = await b.GetStringAsync("/roles/edit/" + role.Id);
        Assert.Contains("value=\"" + existing.Id + "\" checked", page.Replace("checked=\"checked\"", "checked"));

        // 名稱太長的新標籤：不儲存，顯示原因
        page = await (await Html.PostFormListAsync(b, "/roles/edit/" + role.Id, "/roles/edit/" + role.Id, [new("Role.Name", name + "改"), new("Role.Tier", "default"), new("NewTags", new string('長', 21))])).Content.ReadAsStringAsync();
        Assert.Contains("超過 20 字", WebUtility.HtmlDecode(page));
        Assert.Equal(name, await f.DbAsync(db => db.Roles.Where(x => x.Id == role.Id).Select(x => x.Name).SingleAsync()));
    }

    [Fact]
    public async Task 批次加上與拿掉標籤_角色庫與場景設定頁可以篩選()
    {
        var b = Browser();
        await Html.LoginAsync(b);
        var tag = await WithAsync(sp => sp.GetRequiredService<TagService>().CreateAsync("批次" + U(), null, default));
        var r1 = await f.AddRoleAsync("批一" + U());
        var r2 = await f.AddRoleAsync("批二" + U());
        await Html.PostFormListAsync(b, "/roles", "/roles?handler=tag", [new("ids", r1.Id.ToString()), new("ids", r2.Id.ToString()), new("tagId", tag.Id.ToString()), new("mode", "add")]);
        Assert.Contains("已替 2 個角色加上標籤「" + tag.Name + "」", await b.GetStringAsync("/roles"));
        await Html.PostFormListAsync(b, "/roles", "/roles?handler=tag", [new("ids", r1.Id.ToString()), new("ids", r2.Id.ToString()), new("tagId", tag.Id.ToString()), new("mode", "add")]);
        Assert.Contains("已替 0 個角色加上標籤「" + tag.Name + "」（其他 2 個本來就有）", await b.GetStringAsync("/roles"));
        await Html.PostFormListAsync(b, "/roles", "/roles?handler=tag", [new("ids", r1.Id.ToString()), new("tagId", tag.Id.ToString()), new("mode", "remove")]);
        Assert.Equal([r2.Id], await f.DbAsync(db => db.RoleTags.Where(x => x.TagId == tag.Id).Select(x => x.RoleId).ToListAsync()));

        var list = await b.GetStringAsync("/roles");
        Assert.Contains("data-tagf=\"" + tag.Id + "\"", list);
        Assert.Contains("data-tags=\"" + tag.Id + "\"", list);
        var tagsPage = await b.GetStringAsync("/roles/tags");
        Assert.Contains(tag.Name, tagsPage);
        var setup = await b.GetStringAsync("/stages/setup");
        Assert.Contains("\"tagIds\":[" + tag.Id + "]", setup);
    }

    [Fact]
    public async Task 匯出入帶標籤_標籤不進提示也不給用戶端()
    {
        const string secretTag = "標籤不該進提示XYZ";
        var role = await f.AddRoleAsync("有標籤的" + U(), persona: "人格");
        await WithAsync<int>(async sp =>
        {
            var t = sp.GetRequiredService<TagService>();
            var ids = await t.EnsureByNamesAsync([secretTag, "第二個標籤" + U()[..4]], null, default);
            await t.SetRoleTagsAsync(role.Id, ids, default);
            return 0;
        });
        // 角色包匯出帶標籤名稱
        var b = Browser();
        await Html.LoginAsync(b);
        var export = await (await Html.PostFormListAsync(b, "/roles", "/roles?handler=export", [new("ids", role.Id.ToString())])).Content.ReadAsStringAsync();
        var tags = JsonNode.Parse(export)!["roles"]![0]!["tags"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Contains(secretTag, tags);

        // 從角色包新建（逐一決定的畫面送出的格式）：標籤跟著建立
        var newName = "包裡帶標籤" + U();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/conversation/commit")
        {
            Content = JsonContent.Create(new
            {
                pk = true, roomName = "", topic = "", makeRoom = false, merges = Array.Empty<object>(), messages = Array.Empty<object>(),
                roles = new[] { new { action = "new", name = newName, labels = new[] { newName }, tier = "default", color = "", persona = "p", skills = "", style = "", memory = "", srcId = (string?)null, tags = new[] { secretTag, "包裡的新標籤" + U()[..4] } } },
            }),
        };
        req.Headers.Add("X-RoleStage", "1");
        (await b.SendAsync(req)).EnsureSuccessStatusCode();
        var created = await f.DbAsync(db => db.Roles.Include(x => x.Tags).SingleAsync(x => x.Name == newName));
        Assert.Equal(2, created.Tags.Count);

        // 跑一輪：提示裡沒有標籤；用戶端的角色清單也沒有
        var c = await f.ClientAsync(hostAccess: true);
        var id = (await c.PostJson("/api/stages", new { name = "標籤不進提示", topic = "測試", roleIds = new[] { role.Id }, humans = new[] { new { externalId = "u1", name = "小林" } } }))["id"]!.GetValue<int>();
        f.Ai.Respond = _ => FakeAi.Reply(["好"], urgency: 5);
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "開始" });
        await TestFactory.Until(async () => await f.DbAsync(db => db.PromptLogs.AnyAsync(p => p.StageId == id)), what: "送出紀錄");
        await f.IdleAsync(id);
        Assert.False(await f.DbAsync(db => db.PromptLogs.AnyAsync(p => p.Prompt.Contains(secretTag))));
        Assert.DoesNotContain(secretTag, await (await c.GetAsync("/api/roles")).Content.ReadAsStringAsync());

        // 完整備份帶標籤，匯回同一個角色庫（照 id 對到）時補回標籤
        var backup = await WithAsync(sp => sp.GetRequiredService<StageExport>().BackupAsync([id], default));
        Assert.Contains(secretTag, backup);
        await f.DbAsync(async db => { await db.RoleTags.Where(x => x.RoleId == role.Id).ExecuteDeleteAsync(); return 0; });
        await WithAsync(sp => sp.GetRequiredService<StageExport>().ImportBackupAsync(backup, default));
        Assert.Equal(2, await f.DbAsync(db => db.RoleTags.CountAsync(x => x.RoleId == role.Id)));
    }

    [Fact]
    public async Task 編輯頁匯出與複製設定_單一角色的角色包_可選擇含記憶()
    {
        var role = await f.AddRoleAsync("匯出測試" + Guid.NewGuid().ToString("N")[..4], persona: "愛喝咖啡的設計師", memory: "上週去了花蓮");
        var b = Browser();
        await Html.LoginAsync(b);
        var copied = JsonNode.Parse(await b.GetStringAsync($"/roles/edit/{role.Id}?handler=export&memory=false&copy=true"))!;
        Assert.Equal("multi-role-chat-roles", copied["format"]!.GetValue<string>());
        var only = copied["roles"]!.AsArray().Single()!;
        Assert.Equal((role.Name, "愛喝咖啡的設計師", ""), (only["name"]!.GetValue<string>(), only["persona"]!.GetValue<string>(), only["memory"]!.GetValue<string>()));
        var file = await b.GetAsync($"/roles/edit/{role.Id}?handler=export&memory=true");
        Assert.Equal(role.Name + ".json", file.Content.Headers.ContentDisposition!.FileNameStar);
        Assert.Equal("上週去了花蓮", JsonNode.Parse(await file.Content.ReadAsStringAsync())!["roles"]![0]!["memory"]!.GetValue<string>());
        // 編輯頁有這兩個按鈕
        var html = await b.GetStringAsync($"/roles/edit/{role.Id}");
        Assert.Contains("id=\"ex-dl\"", html);
        Assert.Contains("複製設定", html);
        // 沒有登入不能匯出
        Assert.NotEqual(HttpStatusCode.OK, (await Browser().GetAsync($"/roles/edit/{role.Id}?handler=export&copy=true")).StatusCode);
    }
}
