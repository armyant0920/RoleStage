using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Tests;

/// <summary>發言節奏：每次最多幾則（合併多的、拆長段落，不改提示）、三種速度的設定。</summary>
public class PacingTests(TestFactory f) : IClassFixture<TestFactory>
{
    [Fact]
    public void 超過上限的合併最短的相鄰兩則_順序不變()
    {
        Assert.Equal(["一", "二\n三", "四\n五"], Pacing.Shape(["一", "二", "三", "四", "五"], 3));
        Assert.Equal(["好\n我想想\n明天給你"], Pacing.Shape(["好", "我想想", "明天給你"], 1));
        // 沒超過上限、也不長：照原樣
        Assert.Equal(["是的", "我等一下補充"], Pacing.Shape(["是的", "我等一下補充"], 3));
    }

    [Fact]
    public void 一則很長而上限還有空間時_在句尾拆開()
    {
        const string longOne = "整體感覺還可以，但主管問得非常細。我一開始把經歷講得有點漂亮，被追問之後只好承認。SQL 我自評大概 50 分！薪水還在等對方回覆。";
        var three = Pacing.Shape([longOne], 3);
        Assert.Equal(3, three.Count);
        Assert.Equal(longOne, string.Concat(three));
        Assert.EndsWith("。", three[0]);
        // 上限 5：拆成四句
        Assert.Equal(4, Pacing.Shape([longOne], 5).Count);
        // 上限已經用滿就不拆
        Assert.Equal(2, Pacing.Shape([longOne, longOne], 2).Count);
        // 預設 3、範圍 1–5
        Assert.Equal((3, 1, 5), (Pacing.Max(0), Pacing.Max(1), Pacing.Max(9)));
    }

    [Fact]
    public void 真人速度的打字時間依字數_有上下限()
    {
        var rnd = new Random(1);
        Assert.Equal(Pacing.MinTyping, Pacing.Typing("好", rnd));
        Assert.Equal(Pacing.MaxTyping, Pacing.Typing(new string('字', 500), rnd));
        var mid = Pacing.Typing(new string('字', 30), rnd);
        Assert.InRange(mid.TotalSeconds, 30 / Pacing.CharsPerSecond * 0.8, 30 / Pacing.CharsPerSecond * 1.2);
    }

    [Fact]
    public async Task 角色設定每次只說一則_三則併成一則送出_節奏可以用API設定()
    {
        var a = await f.AddRoleAsync("一句話" + Guid.NewGuid().ToString("N")[..4]);
        await f.DbAsync(async db => { (await db.Roles.FirstAsync(x => x.Id == a.Id)).MaxMessages = 1; return await db.SaveChangesAsync(); });
        var c = await f.ClientAsync();
        var id = (await c.PostJson("/api/stages", new { name = "節奏", roleIds = new[] { a.Id }, quietSeconds = 0, maxTurns = 1, pacing = "Human" }))["id"]!.GetValue<int>();
        Assert.Equal(StagePacing.Human, await f.DbAsync(db => db.Stages.Where(x => x.Id == id).Select(x => x.Pacing).SingleAsync()));
        (await c.PatchAsJsonAsync($"/api/stages/{id}", new { pacing = "Instant" })).EnsureSuccessStatusCode();
        Assert.Equal(StagePacing.Instant, await f.DbAsync(db => db.Stages.Where(x => x.Id == id).Select(x => x.Pacing).SingleAsync()));

        f.Ai.Respond = p => FakeAi.For(p, a.Name) ? FakeAi.Reply(["第一句", "第二句", "第三句"], urgency: 8) : FakeAi.Silent();
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "說說看" });
        await TestFactory.Until(async () => await f.DbAsync(db => db.StageMessages.AnyAsync(m => m.StageId == id && m.Kind == MessageKind.Role)), what: "角色發言");
        await f.IdleAsync(id);
        var said = await f.DbAsync(db => db.StageMessages.Where(m => m.StageId == id && m.Kind == MessageKind.Role).Select(m => m.Text).ToListAsync());
        Assert.Equal(["第一句\n第二句\n第三句"], said);
    }
}
