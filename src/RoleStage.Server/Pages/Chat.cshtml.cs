using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using RoleStage.Server.Auth;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages;

/// <summary>邀請連結進來的人看的對話頁（參與者發言、觀察員耳語）。內容都從 /api/stages/{id}/guest 讀。</summary>
public class ChatModel(InviteService invites) : PageModel
{
    public int Id;
    public string BootJson = "{}";

    public async Task<IActionResult> OnGetAsync(int id)
    {
        var inv = await invites.ForUserAsync(User, id, HttpContext.RequestAborted);
        if (inv == null) return User.CanHost(id) ? Redirect("/host/" + id) : NotFound();
        Id = id;
        BootJson = JsonSerializer.Serialize(new { id }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return Page();
    }
}
