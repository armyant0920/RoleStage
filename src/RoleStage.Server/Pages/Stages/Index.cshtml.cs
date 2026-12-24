using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Stages;

public class IndexModel(RoleStageDb db, StageService stages, StageExport export, RoleLibrary lib, PendingImports pending) : PageModel
{
    public sealed record Row(int Id, string Name, string? ExternalRef, string? ClientName, StageStatus Status, bool Archived, string Roles, int Messages, DateTime? LastAt, List<string> Tags)
    {
        /// <summary>來源：建立的用戶端名稱，管理頁建立的是「管理頁」。</summary>
        public string Source => ClientName ?? "管理頁";
    }

    /// <summary>列出的場次用過的標籤與來源（篩選用）。</summary>
    public List<string> AllTags => Stages.SelectMany(s => s.Tags).DistinctBy(t => t.ToLowerInvariant()).Order(StringComparer.Ordinal).ToList();
    public List<string> Sources => Stages.Select(s => s.Source).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>搜尋名稱、場景或角色。</summary>
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    /// <summary>open、ended、archived；空的是全部（不含封存）。</summary>
    [BindProperty(SupportsGet = true)] public string? Show { get; set; }

    public List<Row> Stages = [];
    public string? Error;


    public async Task OnGetAsync()
    {
        var clients = await db.ApiClients.ToDictionaryAsync(c => c.Id, c => c.Name);
        var q = db.Stages.AsNoTracking().Include(s => s.Roles).ThenInclude(r => r.Role).AsSplitQuery();
        q = Show switch
        {
            "archived" => q.Where(s => s.Archived),
            "open" => q.Where(s => !s.Archived && s.Status == StageStatus.Open),
            "ended" => q.Where(s => !s.Archived && s.Status == StageStatus.Ended),
            _ => q.Where(s => !s.Archived),
        };
        if (!string.IsNullOrWhiteSpace(Q))
        {
            var k = Q.Trim();
            q = q.Where(s => s.Name.Contains(k) || s.Topic.Contains(k) || s.Tags.Contains(k) || (s.ExternalRef != null && s.ExternalRef.Contains(k)) || s.Roles.Any(r => r.Role.Name.Contains(k)));
        }
        var list = await q.OrderByDescending(s => s.UpdatedAt).Take(300).ToListAsync();
        var ids = list.Select(s => s.Id).ToList();
        var counts = await db.StageMessages.Where(m => ids.Contains(m.StageId) && !m.HostOnly).GroupBy(m => m.StageId)
            .Select(g => new { g.Key, N = g.Count(), Last = g.Max(m => m.CreatedAt) }).ToDictionaryAsync(x => x.Key);
        Stages = list.Select(s => new Row(s.Id, s.Name, s.ExternalRef, s.ClientId is int c && clients.TryGetValue(c, out var n) ? n : null, s.Status, s.Archived,
            string.Join("、", s.Roles.OrderBy(r => r.Position).Select(r => r.Role.Name)),
            counts.TryGetValue(s.Id, out var x) ? x.N : 0, counts.TryGetValue(s.Id, out var y) ? y.Last : s.UpdatedAt, TagText.List(s.Tags).ToList())).ToList();
    }

    /// <summary>
    /// 備份全部：角色庫的所有角色與所有場次（含封存、不受清單只列 300 場的限制），搬到另一台 RoleStage 或成品用。
    /// </summary>
    public async Task<IActionResult> OnPostBackupAllAsync()
    {
        var ct = HttpContext.RequestAborted;
        var ids = await db.Stages.AsNoTracking().OrderBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
        var json = await export.BackupAsync(ids, ct);
        return File(System.Text.Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", "multi-role-chat-all-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".json");
    }

    /// <summary>載入範例：4 個虛構角色與一場討論（成品的 loadDemo）。</summary>
    public async Task<IActionResult> OnPostDemoAsync()
    {
        var s = await StageTemplates.LoadDemoAsync(db, lib, stages, HttpContext.RequestAborted);
        TempData["Flash"] = "已載入 4 個範例角色。丟一個問題給他們吧";
        return Redirect("/host/" + s.Id);
    }

    /// <summary>勾選的場次：匯出對話（Markdown，多場時打包成 zip）、完整備份、封存、取消封存、刪除。</summary>
    public async Task<IActionResult> OnPostBatchAsync(int[] ids, string? act, bool sys, bool thoughts, bool briefs, bool docs, bool reports, bool retracted, string? tag)
    {
        var ct = HttpContext.RequestAborted;
        ids = ids.Distinct().ToArray();
        if (ids.Length == 0) { TempData["FlashErr"] = "先勾選場次"; return Redirect(Back()); }
        switch (act)
        {
            case "markdown":
            {
                var o = new MarkdownOptions(sys, thoughts, briefs, docs, reports, retracted);
                if (ids.Length == 1)
                {
                    var (name, text) = await export.MarkdownAsync(ids[0], o, ct);
                    return File(System.Text.Encoding.UTF8.GetBytes(text), "text/markdown; charset=utf-8", name);
                }
                var ms = new MemoryStream();
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                {
                    var used = new HashSet<string>();
                    foreach (var id in ids)
                    {
                        var (name, text) = await export.MarkdownAsync(id, o, ct);
                        var entry = name;
                        for (var i = 2; !used.Add(entry); i++) entry = name[..^3] + "-" + i + ".md";
                        await using var w = new StreamWriter(zip.CreateEntry(entry).Open(), new System.Text.UTF8Encoding(false));
                        await w.WriteAsync(text);
                    }
                }
                return File(ms.ToArray(), "application/zip", "rolestage-" + ids.Length + "-chats.zip");
            }
            case "backup":
                return File(System.Text.Encoding.UTF8.GetBytes(await export.BackupAsync(ids, ct)), "application/json; charset=utf-8", "multi-role-chat-" + DateTime.UtcNow.ToString("yyyy-MM-dd") + ".json");
            case "addtag":
            case "removetag":
            {
                tag = (tag ?? "").Trim();
                if (tag.Length == 0) { TempData["FlashErr"] = "請輸入標籤"; break; }
                if (tag.Length > TagText.MaxLength) tag = tag[..TagText.MaxLength];
                var rows = await db.Stages.Where(s => ids.Contains(s.Id)).ToListAsync(ct);
                foreach (var s in rows) s.Tags = act == "addtag" ? TagText.Add(s.Tags, tag) : TagText.Remove(s.Tags, tag);
                await db.SaveChangesAsync(ct);
                TempData["Flash"] = rows.Count + " 場" + (act == "addtag" ? "加上" : "移除") + "標籤「" + tag + "」";
                break;
            }
            case "archive":
            case "unarchive":
                await db.Stages.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(x => x.SetProperty(s => s.Archived, act == "archive"), ct);
                TempData["Flash"] = (act == "archive" ? "已封存 " : "已取消封存 ") + ids.Length + " 場";
                break;
            case "delete":
                var n = 0;
                foreach (var id in ids)
                {
                    try { await stages.DeleteAsync(await stages.GetAsync(id, null, ct), ct); n++; }
                    catch (StageException) { }
                }
                TempData["Flash"] = "已刪除 " + n + " 場";
                break;
        }
        return Redirect(Back());
    }

    private string Back() => "/stages" + (Show != null || Q != null ? "?show=" + Uri.EscapeDataString(Show ?? "") + "&q=" + Uri.EscapeDataString(Q ?? "") : "");

    /// <summary>匯入完整備份（成品或 RoleStage 匯出的 multi-role-chat）或角色包（multi-role-chat-roles）。</summary>
    public async Task<IActionResult> OnPostImportAsync(IFormFile? file, string? text)
    {
        var ct = HttpContext.RequestAborted;
        string json;
        if (file is { Length: > 0 })
        {
            if (file.Length > 200 * 1024 * 1024) { TempData["FlashErr"] = "檔案太大（上限 200 MB）"; return Redirect("/stages#import"); }
            json = await Infrastructure.TextFiles.ReadAsync(file, ct);
        }
        else if (!string.IsNullOrWhiteSpace(text)) json = text;
        else { TempData["FlashErr"] = "請貼上 JSON 或選擇檔案"; return Redirect("/stages#import"); }
        try
        {
            json = StageExport.CleanJson(json);
            // 角色包：和成品一樣先逐一決定新建、整合、覆蓋或略過
            if (json.Contains("\"multi-role-chat-roles\"", StringComparison.Ordinal) && !json.Contains("\"rooms\"", StringComparison.Ordinal))
                return Redirect("/roles/convert?pending=" + pending.Put(json));
            // 場景檔或完整備份：有角色和角色庫的名字相符時，先逐一決定怎麼處理，再匯入場次
            if (await export.RolesToReviewAsync(StageExport.ParseBackup(json), ct) != null)
                return Redirect("/roles/convert?scene=" + pending.Put(json));
            var x = await export.ImportBackupAsync(json, ct);
            TempData["Flash"] = x.Summary();
            // 只匯入一場時直接打開
            if (x.StageIds.Count == 1 && x.Missing.Count == 0) return Redirect("/host/" + x.StageIds[0]);
        }
        catch (StageException e)
        {
            TempData["FlashErr"] = e.Message;
        }
        return Redirect("/stages");
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        try
        {
            await stages.DeleteAsync(await stages.GetAsync(id, null, HttpContext.RequestAborted), HttpContext.RequestAborted);
            TempData["Flash"] = "已刪除";
        }
        catch (StageException e)
        {
            TempData["FlashErr"] = e.Message;
        }
        return Redirect("/stages");
    }
}
