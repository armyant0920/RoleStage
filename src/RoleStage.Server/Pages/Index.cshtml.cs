using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Pages;

public class IndexModel(RoleStageDb db, StageEngine engine, TimeProvider time) : PageModel
{
    public int Providers, OpenStages, TotalStages, Calls24, Errors24;
    public long Tokens24;
    public List<(int Id, string Name, string Status)> Active = [];
    public List<(string Name, int Calls, int Errors, double AvgMs, long In, long Out)> Usage = [];
    public List<PromptLog> RecentErrors = [];
    public List<long> Leaks = [];

    public async Task OnGetAsync()
    {
        var now = time.GetUtcNow().UtcDateTime;
        var since = now.AddHours(-24);
        Providers = await db.AiProviders.CountAsync();
        OpenStages = await db.Stages.CountAsync(s => s.Status == StageStatus.Open);
        TotalStages = await db.Stages.CountAsync();
        var logs = await db.PromptLogs.AsNoTracking().Where(p => p.CreatedAt >= since)
            .Select(p => new { p.ProviderId, p.Error, p.DurationMs, p.InputTokens, p.OutputTokens }).ToListAsync();
        Calls24 = logs.Count;
        Errors24 = logs.Count(l => l.Error != null);
        Tokens24 = logs.Sum(l => (long)(l.InputTokens ?? 0) + (l.OutputTokens ?? 0));
        var names = await db.AiProviders.ToDictionaryAsync(p => p.Id, p => p.Name);
        Usage = logs.GroupBy(l => l.ProviderId).Select(g => (
            g.Key is int k && names.TryGetValue(k, out var n) ? n : "（未知或呼叫前失敗）", g.Count(), g.Count(x => x.Error != null),
            g.Average(x => (double)x.DurationMs), g.Sum(x => (long)(x.InputTokens ?? 0)), g.Sum(x => (long)(x.OutputTokens ?? 0)))).ToList();
        RecentErrors = await db.PromptLogs.AsNoTracking().Where(p => p.Error != null).OrderByDescending(p => p.Id).Take(8).ToListAsync();
        Leaks = await db.PromptLogs.Where(p => p.Leaks != "" && p.CreatedAt >= now.AddDays(-7)).OrderByDescending(p => p.Id).Select(p => p.Id).Take(50).ToListAsync();
        var open = await db.Stages.AsNoTracking().Where(s => s.Status == StageStatus.Open).Select(s => new { s.Id, s.Name }).ToListAsync();
        foreach (var s in open)
        {
            var st = engine.State(s.Id);
            lock (st.Sync)
            {
                if (st.Busy || st.Thinking.Count > 0 || st.Judging)
                    Active.Add((s.Id, s.Name, st.Thinking.Count > 0 ? $"{st.Thinking.Count} 個角色思考中" : st.WaitingHuman ? "等真人說完" : st.Judging ? "目標判定中" : "輪流發言中"));
            }
        }
    }
}
