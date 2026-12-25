using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Pages.Platforms;

/// <summary>
/// 用量：AI 呼叫了幾次、用在哪裡、用哪個來源、多少 token（從送出紀錄統計），以及資料庫裡存了多少平台資料。
/// 送出紀錄跟著場次刪除，所以刪掉的場次的呼叫不在統計裡。
/// </summary>
public class UsageModel(RoleStageDb db, EngineOptions opt, TimeProvider time) : PageModel
{
    public sealed record Row(string Label, int Calls, int Failed, long In, long Out, long Ms)
    {
        public long AvgMs => Calls == 0 ? 0 : Ms / Calls;
    }

    public sealed record Volume(string Label, long Count, string Note);

    /// <summary>期間：1（今天）、7、30 天。</summary>
    public int Days { get; private set; } = 7;
    public Row Total = new("合計", 0, 0, 0, 0, 0);
    public List<Row> ByPurpose = [], ByProvider = [], ByDay = [];
    public List<Volume> Data = [];
    public bool HasSubscription;

    private sealed record Item(DateTime At, PromptPurpose Purpose, StageChannel? Channel, int? ProviderId, bool Failed, int In, int Out, int Ms);

    /// <summary>用途的名稱：角色發言再依場次接在哪裡分開。</summary>
    public static string PurposeName(PromptPurpose p, StageChannel? ch) => p switch
    {
        PromptPurpose.Role => ch switch { StageChannel.Relay => "Team+ 代答（分身寫回覆）", StageChannel.ChatNow => "ChatNow 的 AI 角色發言", _ => "場次裡的角色發言" },
        PromptPurpose.Judge => "目標判定", PromptPurpose.Recap => "前情提要", PromptPurpose.Test => "測試連線",
        PromptPurpose.Memory => ch == StageChannel.ChatNow ? "記憶（ChatNow 自動累積或散會）" : "散會寫記憶", PromptPurpose.Condense => "整理記憶", PromptPurpose.Report => "觀察報告",
        PromptPurpose.Analyze => "分析對話（學習、匯入對話）", PromptPurpose.Merge => "整合角色（學習、匯入對話）",
        PromptPurpose.Trend => "社群：趨勢分析", PromptPurpose.Rehearse => "社群：預演與寫貼文",
        _ => p.ToString(),
    };

    public static string KindName(AiProviderKind k) => k switch
    {
        AiProviderKind.ClaudeCode => "Claude Code（用 Claude 訂閱的額度）",
        AiProviderKind.Anthropic => "Anthropic API（依用量計費）",
        _ => "OpenAI 相容服務",
    };

    public async Task OnGetAsync(int? days)
    {
        Days = days is 1 or 30 ? days.Value : 7;
        var zone = ReplyHours.Zone(opt.TimeZone);
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(time.GetUtcNow().UtcDateTime, zone);
        var since = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localNow.Date.AddDays(1 - Days), DateTimeKind.Unspecified), zone);

        var items = await (from l in db.PromptLogs.AsNoTracking()
                           where l.CreatedAt >= since
                           join s in db.Stages.AsNoTracking() on l.StageId equals s.Id into g
                           from s in g.DefaultIfEmpty()
                           select new Item(l.CreatedAt, l.Purpose, s == null ? null : s.Channel, l.ProviderId, l.Error != null,
                               l.InputTokens ?? 0, l.OutputTokens ?? 0, l.DurationMs)).ToListAsync();
        var providers = await db.AiProviders.AsNoTracking().ToDictionaryAsync(p => p.Id);
        HasSubscription = providers.Values.Any(p => p.Kind == AiProviderKind.ClaudeCode);

        static Row Sum(string label, IEnumerable<Item> xs)
        {
            var l = xs.ToList();
            return new Row(label, l.Count, l.Count(x => x.Failed), l.Sum(x => (long)x.In), l.Sum(x => (long)x.Out), l.Sum(x => (long)x.Ms));
        }
        Total = Sum("合計", items);
        ByPurpose = items.GroupBy(x => PurposeName(x.Purpose, x.Channel)).Select(g => Sum(g.Key, g)).OrderByDescending(r => r.Calls).ToList();
        ByProvider = items.GroupBy(x => x.ProviderId).Select(g => Sum(g.Key is int id && providers.TryGetValue(id, out var p) ? p.Name + "：" + KindName(p.Kind) : "（沒有送出或來源已刪除）", g))
            .OrderByDescending(r => r.Calls).ToList();
        ByDay = items.GroupBy(x => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(x.At, DateTimeKind.Unspecified), zone).Date)
            .OrderByDescending(g => g.Key).Select(g => Sum(g.Key.ToString("MM-dd ddd", System.Globalization.CultureInfo.GetCultureInfo("zh-TW")), g)).ToList();

        // 資料量
        var posts = await db.SocialPosts.AsNoTracking().GroupBy(p => 1).Select(g => new { N = g.Count(), Chars = g.Sum(p => (long)p.Text.Length) }).FirstOrDefaultAsync();
        var relayStages = db.Stages.Where(s => s.Channel == StageChannel.Relay).Select(s => s.Id);
        var relayMsgs = await db.StageMessages.AsNoTracking().Where(m => relayStages.Contains(m.StageId)).GroupBy(m => 1)
            .Select(g => new { N = g.Count(), Chars = g.Sum(m => (long)m.Text.Length) }).FirstOrDefaultAsync();
        var allMsgs = await db.StageMessages.CountAsync();
        var media = await db.SocialMedia.AsNoTracking().GroupBy(m => 1).Select(g => new { N = g.Count(), Bytes = g.Sum(m => (long)m.Bytes) }).FirstOrDefaultAsync();
        var images = await db.StageImages.AsNoTracking().GroupBy(i => 1).Select(g => new { N = g.Count(), Bytes = g.Sum(i => (long)i.Data.Length) }).FirstOrDefaultAsync();
        var logs = await db.PromptLogs.AsNoTracking().GroupBy(l => 1).Select(g => new { N = g.Count(), Chars = g.Sum(l => (long)l.Prompt.Length + (l.Response == null ? 0 : l.Response.Length)) }).FirstOrDefaultAsync();
        static string Mb(double bytes) => bytes < 1024 * 1024 ? (bytes / 1024).ToString("0") + " KB" : (bytes / 1024 / 1024).ToString("0.0") + " MB";
        Data =
        [
            new("Threads 貼文與留言", posts?.N ?? 0, "文字約 " + Mb((posts?.Chars ?? 0) * 2.0)),
            new("Threads 貼文的圖片與影片封面", media?.N ?? 0, "約 " + Mb(media?.Bytes ?? 0) + "（影片只存封面與網址）"),
            new("Threads 帳號", await db.SocialAccounts.CountAsync(), ""),
            new("Threads 動態", await db.SocialNotices.CountAsync(), ""),
            new("Team+ 存下的訊息", relayMsgs?.N ?? 0, "文字約 " + Mb((relayMsgs?.Chars ?? 0) * 2.0)),
            new("所有場次的訊息（含 Team+、ChatNow）", allMsgs, ""),
            new("圖片（Team+ 的相片、場次的附圖）", images?.N ?? 0, "約 " + Mb(images?.Bytes ?? 0)),
            new("送出紀錄（每次 AI 呼叫的完整提示與回覆）", logs?.N ?? 0, "文字約 " + Mb((logs?.Chars ?? 0) * 2.0)),
        ];
    }
}
