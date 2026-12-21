using RoleStage.Server.Engine;

namespace RoleStage.Server.Tests;

/// <summary>角色回覆時段的格式與判斷。</summary>
public class ReplyHoursTests
{
    private static bool Open(string text, string local)
    {
        var w = ReplyHours.Parse(text, out var error);
        Assert.Null(error);
        return ReplyHours.IsOpen(w, DateTime.Parse(local));
    }

    [Fact]
    public void 星期與時間_多段_跨午夜()
    {
        // 2026-12-21 是週一
        const string work = "一至五 09:00-12:00 13:30-18:00\n六日 10:00-22:00";
        Assert.True(Open(work, "2026-12-21 09:00"));
        Assert.False(Open(work, "2026-12-21 12:30"));
        Assert.True(Open(work, "2026-12-21 17:59"));
        Assert.False(Open(work, "2026-12-21 18:00"));
        Assert.True(Open(work, "2026-12-26 21:00"));   // 週六
        Assert.False(Open(work, "2026-12-26 09:00"));
        Assert.True(Open(work, "2026-12-27 10:00"));   // 週日
        // 沒寫星期是每天；跨午夜屬於開始那天
        Assert.True(Open("23:00-01:30", "2026-12-21 23:30"));
        Assert.True(Open("23:00-01:30", "2026-12-22 01:00"));
        Assert.False(Open("23:00-01:30", "2026-12-22 02:00"));
        Assert.True(Open("五 22:00-02:00", "2026-12-26 01:00"));  // 週五晚上延到週六凌晨
        Assert.False(Open("五 22:00-02:00", "2026-12-27 01:00"));
        // 分號、頓號、單日
        Assert.True(Open("一、三 08:00-09:00；日 20:00-21:00", "2026-12-23 08:30"));
        Assert.True(Open("天 20:00-21:00", "2026-12-27 20:30"));
        Assert.True(Open("一至日 00:00-24:00", "2026-12-25 03:00"));
        // 空白：隨時
        Assert.True(Open("", "2026-12-21 03:00"));
    }

    [Theory]
    [InlineData("早上九點到晚上六點")]
    [InlineData("一至五 25:00-26:00")]
    [InlineData("一至五 09:00-09:00")]
    [InlineData("月 09:00-18:00")]
    [InlineData("五至一 09:00-18:00")]
    public void 看不懂的格式說明原因(string text)
    {
        ReplyHours.Parse(text, out var error);
        Assert.NotNull(error);
    }
}
