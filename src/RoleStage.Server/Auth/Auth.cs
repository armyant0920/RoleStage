using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Auth;

public static class AuthNames
{
    public const string Cookie = "Cookies";
    public const string ApiKey = "ApiKey";
    public const string AdminPolicy = "Admin";
    public const string ClientPolicy = "Client";
    public const string AdminRole = "Admin";
    /// <summary>主持人權限的宣告：值是場次編號。</summary>
    public const string HostClaim = "rs:host";
    public const string ClientIdClaim = "rs:client";
    public const string HostAccessClaim = "rs:hostaccess";
    /// <summary>邀請連結進來的人：值是邀請編號（可以有好幾個）。</summary>
    public const string GuestClaim = "rs:guest";
}

public static class UserExtensions
{
    public static bool IsAdmin(this ClaimsPrincipal u) => u.IsInRole(AuthNames.AdminRole);

    /// <summary>管理員，或以主持連結進來的這一場主持人。</summary>
    public static bool CanHost(this ClaimsPrincipal u, int stageId)
        => u.IsAdmin() || u.HasClaim(AuthNames.HostClaim, stageId.ToString());

    public static int? ClientId(this ClaimsPrincipal u)
        => int.TryParse(u.FindFirstValue(AuthNames.ClientIdClaim), out var id) ? id : null;

    public static bool HasHostAccess(this ClaimsPrincipal u) => u.HasClaim(AuthNames.HostAccessClaim, "true");
}

/// <summary>用戶端以 <c>Authorization: Bearer rsk_…</c> 呼叫 API。</summary>
public sealed class ApiKeyHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IServiceScopeFactory scopes,
    TimeProvider time) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var h = Request.Headers.Authorization.ToString();
        if (!h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var key = h["Bearer ".Length..].Trim();
        if (!key.StartsWith("rsk_", StringComparison.Ordinal)) return AuthenticateResult.NoResult();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        var hash = Secrets.HashKey(key);
        var c = await db.ApiClients.FirstOrDefaultAsync(x => x.KeyHash == hash);
        if (c == null || c.IsDisabled) return AuthenticateResult.Fail("金鑰無效或已停用");
        var now = time.GetUtcNow().UtcDateTime;
        if (c.LastUsedAt == null || now - c.LastUsedAt > TimeSpan.FromMinutes(1))
        {
            c.LastUsedAt = now;
            await db.SaveChangesAsync();
        }
        var id = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, c.Name),
            new Claim(AuthNames.ClientIdClaim, c.Id.ToString()),
            new Claim(AuthNames.HostAccessClaim, c.HostAccess ? "true" : "false"),
        ], AuthNames.ApiKey);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), AuthNames.ApiKey));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        => ApiProblem.WriteAsync(Context, 401, "unauthorized", "需要有效的用戶端金鑰（Authorization: Bearer rsk_…）");

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        => ApiProblem.WriteAsync(Context, 403, "forbidden", "這把金鑰沒有權限");
}

/// <summary>主持連結：短效、簽章，帶進某一場的主持頁。</summary>
public sealed class HostLinks(IDataProtectionProvider dp, TimeProvider time)
{
    private readonly ITimeLimitedDataProtector _p = dp.CreateProtector("RoleStage.HostLink.v1").ToTimeLimitedDataProtector();
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public (string Token, DateTime ExpiresAt) Create(int stageId, string? hostExternalId)
    {
        var exp = time.GetUtcNow().Add(Lifetime);
        return (_p.Protect(stageId + "|" + (hostExternalId ?? ""), exp), exp.UtcDateTime);
    }

    public (int StageId, string? HostExternalId)? Read(string token)
    {
        try
        {
            var s = _p.Unprotect(token, out var exp);
            if (exp < time.GetUtcNow()) return null;
            var parts = s.Split('|', 2);
            return int.TryParse(parts[0], out var id) ? (id, parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null) : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
