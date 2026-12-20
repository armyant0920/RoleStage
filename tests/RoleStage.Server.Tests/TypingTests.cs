using System.Diagnostics;

namespace RoleStage.Server.Tests;

/// <summary>真人正在輸入時，角色先不開口（成品的 hostTyping）。</summary>
public class TypingTests(TestFactory f) : IClassFixture<TestFactory>
{
    [Fact]
    public async Task 正在輸入時角色先等_停止輸入後才開始()
    {
        var a = await f.AddRoleAsync("阿哲" + Guid.NewGuid().ToString("N")[..4]);
        var c = await f.ClientAsync();
        var id = (await c.PostJson("/api/stages", new { name = "輸入中", roleIds = new[] { a.Id }, quietSeconds = 0, maxTurns = 1 }))["id"]!.GetValue<int>();
        var asked = 0;
        f.Ai.Respond = _ => { Interlocked.Increment(ref asked); return FakeAi.Silent(); };
        (await c.PostAsync($"/api/stages/{id}/typing", null)).EnsureSuccessStatusCode();
        var sw = Stopwatch.StartNew();
        await c.PostJson($"/api/stages/{id}/messages", new { human = new { externalId = "u1", name = "小林" }, text = "我先說一句" });
        // 持續輸入 2 秒：這段時間角色不會被問
        while (sw.ElapsedMilliseconds < 2000)
        {
            (await c.PostAsync($"/api/stages/{id}/typing", null)).EnsureSuccessStatusCode();
            await Task.Delay(400);
        }
        Assert.Equal(0, Volatile.Read(ref asked));
        // 停止輸入後（4.5 秒內）開始
        await TestFactory.Until(() => Task.FromResult(Volatile.Read(ref asked) > 0), 10000, "角色被問");
        Assert.True(sw.ElapsedMilliseconds >= 2000);
        await f.IdleAsync(id);
    }
}
