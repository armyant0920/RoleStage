using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Platforms;

namespace RoleStage.Server.Pages.Platforms;

/// <summary>平台總覽：每個平台一張卡片（連線狀態、處理中的對話、待確認的草稿與學習建議），點進去是該平台的管理頁。</summary>
public class IndexModel(RoleStageDb db, RoleStage.Server.Infrastructure.DataMaintenance maint, TimeProvider time) : PageModel
{
    /// <summary>Stats：卡片上的幾個數字（名稱、數字、要不要提醒）。</summary>
    public sealed record Card(PlatformInfo Info, List<(string Label, int N, bool Warn)> Stats, int Drafts, DateTime? LastSeen, string? Agent);

    public List<Card> Cards = [];
    public int Suggestions;
    /// <summary>資料庫超過警示門檻或接近上限時的提醒。</summary>
    public string? DataWarning;
    public DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task OnGetAsync()
    {
        var convs = await db.RelayConversations.AsNoTracking()
            .GroupBy(c => c.Platform)
            .Select(g => new
            {
                g.Key,
                All = g.Count(),
                Reading = g.Count(c => c.Mode == RelayMode.ReadOnly || c.Mode == RelayMode.Draft || c.Mode == RelayMode.Auto),
                Clients = g.Select(c => c.ClientId).Distinct().ToList(),
            }).ToListAsync();
        var drafts = await (from m in db.StageMessages
                            join c in db.RelayConversations on m.StageId equals c.StageId
                            where m.Kind == MessageKind.Role && m.RetractedAt == null && (m.OutboundState == OutboundState.Draft || m.OutboundState == OutboundState.Pending)
                            group m by c.Platform into g
                            select new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
        var profiles = await db.RelayProfiles.AsNoTracking().ToListAsync();
        Suggestions = await db.RelaySuggestions.CountAsync(s => s.Status == RelaySuggestionStatus.New);
        DataWarning = await maint.WarningAsync(HttpContext.RequestAborted);
        foreach (var p in PlatformCatalog.All)
        {
            var c = convs.FirstOrDefault(x => x.Key == p.Key);
            var prof = c == null ? [] : profiles.Where(x => c.Clients.Contains(x.ClientId)).ToList();
            var last = prof.Where(x => x.LastSeenAt != null).OrderByDescending(x => x.LastSeenAt).FirstOrDefault();
            if (p.Kind == PlatformKind.Social)
            {
                var accounts = await db.SocialAccounts.AsNoTracking().Where(a => a.Platform == p.Key).GroupBy(a => 1)
                    .Select(g => new { All = g.Count(), Tracked = g.Count(a => a.Tracked) }).FirstOrDefaultAsync();
                var posts = await db.SocialPosts.CountAsync(x => x.Platform == p.Key);
                var prefix = "social-seen:";
                var seen = (await db.AppSettings.AsNoTracking().Where(s => s.Key.StartsWith(prefix) && s.Key.EndsWith(":" + p.Key)).Select(s => s.Value).ToListAsync())
                    .Select(v => v.Split('|', 2)).Select(v => (At: DateTime.TryParse(v[0], null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTime?)null, Agent: v.Length > 1 ? v[1] : null))
                    .Where(v => v.At != null).OrderByDescending(v => v.At).FirstOrDefault();
                Cards.Add(new Card(p, [("追蹤的帳號", accounts?.Tracked ?? 0, false), ("看過的帳號", accounts?.All ?? 0, false), ("存下的貼文", posts, false)], 0, seen.At, seen.Agent));
                continue;
            }
            Cards.Add(new Card(p, [("對話", c?.All ?? 0, false), ("處理中", c?.Reading ?? 0, false), ("待確認的回覆", drafts.GetValueOrDefault(p.Key), drafts.GetValueOrDefault(p.Key) > 0)],
                drafts.GetValueOrDefault(p.Key), last?.LastSeenAt, last?.AgentInfo));
        }
    }
}
