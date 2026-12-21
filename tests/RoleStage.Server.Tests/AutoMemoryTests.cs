using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Tests;

/// <summary>
/// 自動累積記憶：接到聊天群組的場次安靜下來、有足夠的新對話時，開了開關的角色把這段對話寫進記憶；
/// 只帶上次寫記憶之後的對話；RoleStage 自己的聊天室不受影響；散會手動寫入也算進度。
/// </summary>
public class AutoMemoryTests(TestFactory f) : IClassFixture<TestFactory>
{
    private const string Ask = "之後還想記得的重點";

    private async Task<(int StageId, Role A, Role B, HttpClient C)> SetupAsync(bool channel = true)
    {
        var a = await f.AddRoleAsync("自動記憶甲" + Guid.NewGuid().ToString("N")[..4], persona: "愛爬山的上班族");
        var b = await f.AddRoleAsync("自動記憶乙" + Guid.NewGuid().ToString("N")[..4], persona: "不想記事的人");
        await f.DbAsync(async db => { (await db.Roles.FirstAsync(r => r.Id == a.Id)).AutoMemory = true; return await db.SaveChangesAsync(); });
        var c = await f.ClientAsync();
        var id = (await c.PostJson("/api/stages", new { name = "週末群組", roleIds = new[] { a.Id, b.Id }, quietSeconds = 0, maxTurns = 1 }))["id"]!.GetValue<int>();
        if (channel) await f.DbAsync(async db => { (await db.Stages.FirstAsync(s => s.Id == id)).Channel = StageChannel.ChatNow; return await db.SaveChangesAsync(); });
        return (id, a, b, c);
    }

    private async Task SayAsync(HttpClient c, int stageId, params string[] lines)
    {
        foreach (var t in lines) await c.PostJson($"/api/stages/{stageId}/messages", new { human = new { externalId = "u1", name = "小林" }, text = t });
        await f.IdleAsync(stageId);
    }

    [Fact]
    public async Task 安靜而且有足夠的新對話時寫進記憶_只帶新的對話_沒開的角色不動()
    {
        var opt = f.Services.GetRequiredService<EngineOptions>();
        var worker = f.Services.GetRequiredService<AutoMemoryWorker>();
        var x = await SetupAsync();
        var prompts = new ConcurrentQueue<string>();
        f.Ai.Respond = p =>
        {
            if (!p.Contains(Ask)) return FakeAi.Silent();
            prompts.Enqueue(p);
            return p.Contains("第二批") ? "小林說他下週要去日本" : "小林說他週六要去爬山";
        };
        opt.AutoMemoryMinMessages = 3;
        opt.AutoMemoryQuietMinutes = 0;
        try
        {
            // 新對話不夠：不寫
            await SayAsync(x.C, x.StageId, "我週六要去爬山", "有人要一起嗎");
            Assert.Equal(0, await worker.TickAsync(default));

            await SayAsync(x.C, x.StageId, "早上七點出發");
            Assert.Equal(1, await worker.TickAsync(default));
            var a = await f.DbAsync(db => db.Roles.AsNoTracking().FirstAsync(r => r.Id == x.A.Id));
            Assert.Matches(@"^【\d+/\d+/\d+ 週末群組】小林說他週六要去爬山$", a.Memory);
            Assert.True(await f.DbAsync(db => db.RoleVersions.AnyAsync(v => v.RoleId == x.A.Id && v.Reason == "自動累積記憶前（週末群組）")));
            Assert.Equal("", (await f.DbAsync(db => db.Roles.AsNoTracking().FirstAsync(r => r.Id == x.B.Id))).Memory);
            Assert.Single(prompts);
            Assert.Contains("我週六要去爬山", prompts.Single());
            Assert.DoesNotContain(prompts, p => p.Contains(x.B.Name + "」。\n人格與背景"));

            // 沒有新對話：不再寫
            Assert.Equal(0, await worker.TickAsync(default));

            // 第二批：只帶上次之後的對話，接在原本的記憶後面
            await SayAsync(x.C, x.StageId, "第二批：我下週要去日本", "要帶什麼伴手禮", "大家有推薦嗎");
            Assert.Equal(1, await worker.TickAsync(default));
            var second = prompts.Last();
            Assert.Contains("第二批：我下週要去日本", second);
            Assert.DoesNotContain("我週六要去爬山", second);
            Assert.Contains("既有記憶：【", second);
            a = await f.DbAsync(db => db.Roles.AsNoTracking().FirstAsync(r => r.Id == x.A.Id));
            Assert.EndsWith("】小林說他下週要去日本", a.Memory);
            Assert.Equal(2, a.Memory.Split('\n').Length);

            // 還沒安靜夠久：不寫
            opt.AutoMemoryQuietMinutes = 30;
            await SayAsync(x.C, x.StageId, "第三批一", "第三批二", "第三批三");
            Assert.Equal(0, await worker.TickAsync(default));
        }
        finally
        {
            opt.AutoMemoryMinMessages = 6;
            opt.AutoMemoryQuietMinutes = 30;
        }
    }

    [Fact]
    public async Task RoleStage自己的聊天室不自動寫_散會手動寫入也算進度()
    {
        var opt = f.Services.GetRequiredService<EngineOptions>();
        var worker = f.Services.GetRequiredService<AutoMemoryWorker>();
        f.Ai.Respond = p => p.Contains(Ask) ? "記得這件事" : FakeAi.Silent();
        opt.AutoMemoryMinMessages = 2;
        opt.AutoMemoryQuietMinutes = 0;
        try
        {
            var own = await SetupAsync(channel: false);
            await SayAsync(own.C, own.StageId, "一", "二", "三");
            await worker.TickAsync(default);
            Assert.Equal("", (await f.DbAsync(db => db.Roles.AsNoTracking().FirstAsync(r => r.Id == own.A.Id))).Memory);

            var x = await SetupAsync();
            await SayAsync(x.C, x.StageId, "手動之前一", "手動之前二");
            await f.Services.GetRequiredService<MeetingService>().SaveMemoriesAsync(x.StageId, [new MemoryItem(x.A.Id, "主持人幫我寫的記憶")], default);
            var seq = await f.DbAsync(db => db.StageRoles.Where(r => r.StageId == x.StageId && r.RoleId == x.A.Id).Select(r => r.MemorySeq).SingleAsync());
            Assert.True(seq > 0);
            // 手動寫過之後沒有新對話：不重複寫
            await worker.TickAsync(default);
            var memory = (await f.DbAsync(db => db.Roles.AsNoTracking().FirstAsync(r => r.Id == x.A.Id))).Memory;
            Assert.EndsWith("】主持人幫我寫的記憶", memory);
            Assert.Single(memory.Split('\n'));
        }
        finally
        {
            opt.AutoMemoryMinMessages = 6;
            opt.AutoMemoryQuietMinutes = 30;
        }
    }
}
