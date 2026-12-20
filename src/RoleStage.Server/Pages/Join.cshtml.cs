using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Auth;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Pages;

/// <summary>邀請連結的入口：參與者填稱呼，觀察員確認代表的角色，然後進到對話頁。</summary>
public class JoinModel(InviteService invites, RoleStageDb db) : PageModel
{
    public StageInvite? Invite;
    public string StageName = "";
    public string? RoleName;
    [BindProperty(SupportsGet = true)] public string? T { get; set; }
    [BindProperty] public string? Name { get; set; }

    private async Task LoadAsync()
    {
        Invite = await invites.FindAsync(T, HttpContext.RequestAborted);
        if (Invite == null) return;
        StageName = await db.Stages.Where(s => s.Id == Invite.StageId).Select(s => s.Name).FirstAsync();
        if (Invite.RoleId != null) RoleName = await db.Roles.Where(r => r.Id == Invite.RoleId).Select(r => r.Name).FirstOrDefaultAsync();
    }

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadAsync();
        if (Invite == null) return Page();
        var claim = await invites.JoinAsync(Invite, Name, HttpContext.RequestAborted);
        // 保留已有的登入（例如管理員），加上這個邀請
        var claims = User.Identity?.IsAuthenticated == true && User.Identity.AuthenticationType == AuthNames.Cookie
            ? User.Claims.Where(c => !(c.Type == AuthNames.GuestClaim && c.Value == claim.Value)).ToList()
            : [new Claim(ClaimTypes.Name, Invite.Name)];
        claims.Add(claim);
        await HttpContext.SignInAsync(AuthNames.Cookie, new ClaimsPrincipal(new ClaimsIdentity(claims, AuthNames.Cookie)));
        return Redirect("/chat/" + Invite.StageId);
    }
}
