using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Platforms;

namespace RoleStage.Server.Pages.Platforms;

/// <summary>平台總覽：每個平台一張卡片（連線狀態、處理中的對話、待確認的草稿與學習建議），點進去是該平台的管理頁。</summary>
public class IndexModel(RoleStageDb db, TimeProvider time) : PageModel
{
    public sealed record Card(PlatformInfo Info, int Conversations, int Reading, int Drafts, DateTime? LastSeen, string? Agent);

    public List<Card> Cards = [];
    public int Suggestions;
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
        foreach (var p in PlatformCatalog.All)
        {
            var c = convs.FirstOrDefault(x => x.Key == p.Key);
            var prof = c == null ? [] : profiles.Where(x => c.Clients.Contains(x.ClientId)).ToList();
            var last = prof.Where(x => x.LastSeenAt != null).OrderByDescending(x => x.LastSeenAt).FirstOrDefault();
            Cards.Add(new Card(p, c?.All ?? 0, c?.Reading ?? 0, drafts.GetValueOrDefault(p.Key), last?.LastSeenAt, last?.AgentInfo));
        }
    }
}
