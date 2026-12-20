using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Server.Auth;

namespace RoleStage.Server.Pages;

/// <summary>用主持連結進來：登入成這一場的主持人（保留已有的其他場次權限）。</summary>
public class HostEnterModel(HostLinks links, RoleStageDb db) : PageModel
{
    public async Task<IActionResult> OnGetAsync(string? t)
    {
        var link = t == null ? null : links.Read(t);
        if (link == null || !await db.Stages.AnyAsync(s => s.Id == link.Value.StageId)) return Page();
        var id = link.Value.StageId;
        if (!User.CanHost(id))
        {
            var claims = User.Identity?.IsAuthenticated == true && User.Identity.AuthenticationType == AuthNames.Cookie
                ? User.Claims.ToList()
                : [new Claim(ClaimTypes.Name, "主持人")];
            claims.Add(new Claim(AuthNames.HostClaim, id.ToString()));
            await HttpContext.SignInAsync(AuthNames.Cookie, new ClaimsPrincipal(new ClaimsIdentity(claims, AuthNames.Cookie)));
        }
        return Redirect("/host/" + id);
    }
}
