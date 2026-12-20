using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Stages;

public class IndexModel(RoleStageDb db, StageService stages, StageExport export, RoleLibrary lib) : PageModel
{
    public sealed record Row(int Id, string Name, string? ExternalRef, string? ClientName, StageStatus Status, bool Archived, string Roles, int Messages, DateTime? LastAt);

    /// <summary>搜尋名稱、場景或角色。</summary>
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    /// <summary>open、ended、archived；空的是全部（不含封存）。</summary>
    [BindProperty(SupportsGet = true)] public string? Show { get; set; }

    public List<Row> Stages = [];
    public List<Role> AllRoles = [];
    public string? Error;

    /// <summary>試聊場次裡代表管理員的真人編號。</summary>
    public const string HostHumanId = "host";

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
            q = q.Where(s => s.Name.Contains(k) || s.Topic.Contains(k) || (s.ExternalRef != null && s.ExternalRef.Contains(k)) || s.Roles.Any(r => r.Role.Name.Contains(k)));
        }
        var list = await q.OrderByDescending(s => s.UpdatedAt).Take(300).ToListAsync();
        var ids = list.Select(s => s.Id).ToList();
        var counts = await db.StageMessages.Where(m => ids.Contains(m.StageId) && !m.HostOnly).GroupBy(m => m.StageId)
            .Select(g => new { g.Key, N = g.Count(), Last = g.Max(m => m.CreatedAt) }).ToDictionaryAsync(x => x.Key);
        Stages = list.Select(s => new Row(s.Id, s.Name, s.ExternalRef, s.ClientId is int c && clients.TryGetValue(c, out var n) ? n : null, s.Status, s.Archived,
            string.Join("、", s.Roles.OrderBy(r => r.Position).Select(r => r.Role.Name)),
            counts.TryGetValue(s.Id, out var x) ? x.N : 0, counts.TryGetValue(s.Id, out var y) ? y.Last : s.UpdatedAt)).ToList();
        AllRoles = await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync();
    }

    public async Task<IActionResult> OnPostCreateAsync(string? name, string? topic, string? humanName, string? humanIdentity, int[] roleIds)
    {
        var ct = HttpContext.RequestAborted;
        var s = await stages.CreateAsync(null, name ?? "", topic, null, roleIds, ct);
        s.HostExternalId = HostHumanId;
        await stages.SaveAsync(s, ct);
        await stages.UpsertHumanAsync(s, new HumanInput(HostHumanId, string.IsNullOrWhiteSpace(humanName) ? "主持人" : humanName, humanIdentity ?? ""), ct);
        return Redirect("/host/" + s.Id);
    }

    /// <summary>勾選的場次：匯出對話（Markdown，多場時打包成 zip）、完整備份、封存、取消封存、刪除。</summary>
    public async Task<IActionResult> OnPostBatchAsync(int[] ids, string? act, bool sys, bool thoughts, bool briefs, bool docs, bool reports, bool retracted)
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
    public async Task<IActionResult> OnPostImportAsync(IFormFile? file)
    {
        var ct = HttpContext.RequestAborted;
        if (file == null || file.Length == 0) { TempData["FlashErr"] = "請選擇檔案"; return Redirect("/stages"); }
        if (file.Length > 200 * 1024 * 1024) { TempData["FlashErr"] = "檔案太大（上限 200 MB）"; return Redirect("/stages"); }
        string json;
        using (var r = new StreamReader(file.OpenReadStream())) json = await r.ReadToEndAsync(ct);
        try
        {
            if (json.Contains("\"multi-role-chat-roles\"", StringComparison.Ordinal) && !json.Contains("\"rooms\"", StringComparison.Ordinal))
            {
                var x = await lib.ImportAsync(json, true, ct);
                TempData["Flash"] = "這是角色包：新增 " + x.Added + " 個、更新 " + x.Updated + " 個角色。";
            }
            else
            {
                var x = await export.ImportBackupAsync(json, ct);
                TempData["Flash"] = "已匯入 " + x.Roles + " 個角色、" + x.Stages + " 場" + (x.Missing.Count > 0 ? "；角色庫裡找不到：" + string.Join("、", x.Missing) + "，這些角色沒有加進場次" : "");
            }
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
