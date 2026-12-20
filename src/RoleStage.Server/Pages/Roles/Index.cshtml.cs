using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages.Roles;

public class IndexModel(RoleStageDb db, RoleLibrary lib, TimeProvider time) : PageModel
{
    public List<Role> Roles = [];
    public string? ImportMessage, Error;

    public async Task OnGetAsync() => Roles = await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync();

    public async Task<IActionResult> OnPostImportAsync(IFormFile? file, string? json, bool includeMemory)
    {
        var text = json;
        if (file != null && file.Length > 0)
        {
            if (file.Length > 5_000_000) { Error = "檔案太大"; await OnGetAsync(); return Page(); }
            using var r = new StreamReader(file.OpenReadStream(), Encoding.UTF8);
            text = await r.ReadToEndAsync();
        }
        if (string.IsNullOrWhiteSpace(text)) { Error = "請選擇檔案或貼上 JSON"; await OnGetAsync(); return Page(); }
        try
        {
            var res = await lib.ImportAsync(text, includeMemory, HttpContext.RequestAborted);
            ImportMessage = $"匯入完成：新增 {res.Added} 個、更新 {res.Updated} 個" + (res.Skipped.Count > 0 ? "；略過 " + string.Join("、", res.Skipped) : "") + "。";
        }
        catch (StageException e)
        {
            Error = e.Message;
        }
        await OnGetAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostExportAsync(int[] ids, bool includeMemory)
    {
        var q = db.Roles.AsNoTracking();
        if (ids.Length > 0) q = q.Where(r => ids.Contains(r.Id));
        var roles = await q.OrderBy(r => r.Name).ToListAsync();
        var json = RoleLibrary.Export(roles, includeMemory, time.GetUtcNow().UtcDateTime);
        return File(Encoding.UTF8.GetBytes(json), "application/json", $"roles-{time.GetUtcNow():yyyyMMdd-HHmm}.json");
    }
}
