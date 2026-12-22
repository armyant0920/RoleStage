using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using RoleStage.Data;
using RoleStage.Server.Auth;
using RoleStage.Server.Channels;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

namespace RoleStage.Server.Api;

public sealed record CnConnectionRequest(string? ChatNowUrl);
public sealed record CnConnectionDto(string ChatNowUrl, string WebhookUrl);
public sealed record CnBotRequest(int BotUserId, string? Token, string? WebhookSecret);
public sealed record CnBotDto(int RoleId, int BotUserId);
public sealed record CnUserInput(int UserId, string? Name);
public sealed record CnAddRoleRequest(int RoleId, string? ConversationName, CnUserInput? Host);

/// <summary>
/// ChatNow 接頭（DESIGN 4.5）。ChatNow 以自己的用戶端金鑰呼叫：登記角色機器人、把角色加入群組、取得主持連結。
/// Webhook 不帶金鑰，以機器人的密鑰驗證簽章。私密內容都不經過這裡。
/// </summary>
[ApiController]
[Route("api/chatnow")]
[Authorize(Policy = AuthNames.ClientPolicy)]
public sealed class ChatNowController(RoleStageDb db, ChatNowService chatnow, ChannelWorker worker, HostLinks links, Secrets secrets,
    IMemoryCache seen, TimeProvider time) : ControllerBase
{
    /// <summary>Webhook 的時間戳記和現在差超過這個就拒絕（防止舊的請求被重送）。</summary>
    public static readonly TimeSpan MaxSkew = TimeSpan.FromMinutes(5);

    private int? ClientId => User.ClientId();

    private async Task<ActionResult<T>> Run<T>(Func<int, Task<T>> f)
    {
        if (ClientId is not int cid) return ApiProblem.Create(403, "client_required", "需要用戶端金鑰");
        try { return await f(cid); }
        catch (StageException e) { return ApiProblem.Create(e.Status, e.Code, e.Message); }
    }

    private string WebhookUrl(int clientId) => $"{Request.Scheme}://{Request.Host}{Request.PathBase}/api/chatnow/webhook/{clientId}";

    /// <summary>記下 ChatNow 的網址，回傳要設給角色機器人的 Webhook 網址。ChatNow 的「測試連線」也用這個。</summary>
    [HttpPut("connection")]
    public Task<ActionResult<CnConnectionDto>> Connection(CnConnectionRequest req, CancellationToken ct) => Run(async cid =>
    {
        var c = await chatnow.SetConnectionAsync(cid, req.ChatNowUrl, ct);
        return new CnConnectionDto(c.ChatNowUrl!, WebhookUrl(cid));
    });

    /// <summary>
    /// 已登記的角色機器人。權杖或密鑰在這台電腦解不開的（換了電腦、重新下載程式到別的資料夾）不列出：
    /// ChatNow 會把它當成還沒有帳號，管理員用原本的帳號名稱「建立帳號」時，ChatNow 沿用那個帳號並重新產生權杖交過來。
    /// </summary>
    [HttpGet("role-bots")]
    public Task<ActionResult<List<CnBotDto>>> Bots(CancellationToken ct) => Run(async cid =>
        (await chatnow.BotsAsync(cid, ct)).Where(b => !secrets.Unreadable(b.Token) && !secrets.Unreadable(b.WebhookSecret))
            .Select(b => new CnBotDto(b.RoleId, b.BotUserId)).ToList());

    /// <summary>登記或更新角色的機器人（權杖與 Webhook 密鑰加密存放，之後不會再回傳）。</summary>
    [HttpPut("role-bots/{roleId:int}")]
    public Task<ActionResult<CnBotDto>> SetBot(int roleId, CnBotRequest req, CancellationToken ct) => Run(async cid =>
    {
        var b = await chatnow.SetBotAsync(cid, roleId, req.BotUserId, req.Token, req.WebhookSecret, ct);
        return new CnBotDto(b.RoleId, b.BotUserId);
    });

    /// <summary>這個群組綁定的場次與在場角色；還沒有就回 404。</summary>
    [HttpGet("conversations/{conversationId:long}")]
    public Task<ActionResult<CnStageDto>> Get(long conversationId, CancellationToken ct) => Run(async cid =>
        await chatnow.GetAsync(cid, conversationId, ct) ?? throw new StageException(404, "stage_not_found", "這個群組還沒有加入 AI 角色"));

    /// <summary>角色加入群組（ChatNow 要先把角色的機器人加進群組）。沒有場次就建立並綁定。</summary>
    [HttpPost("conversations/{conversationId:long}/roles")]
    public Task<ActionResult<CnStageDto>> AddRole(long conversationId, CnAddRoleRequest req, CancellationToken ct) => Run(cid =>
        chatnow.AddRoleAsync(cid, conversationId, req.RoleId, req.ConversationName, req.Host?.UserId, req.Host?.Name, ct));

    [HttpDelete("conversations/{conversationId:long}/roles/{roleId:int}")]
    public async Task<IActionResult> RemoveRole(long conversationId, int roleId, CancellationToken ct)
    {
        if (ClientId is not int cid) return ApiProblem.Create(403, "client_required", "需要用戶端金鑰");
        await chatnow.RemoveRoleAsync(cid, conversationId, roleId, ct);
        return NoContent();
    }

    /// <summary>主持連結：這個人成為主持人，用瀏覽器打開 RoleStage 的主持頁（10 分鐘內有效，只能進這一場）。</summary>
    [HttpPost("conversations/{conversationId:long}/host-link")]
    public Task<ActionResult<HostLinkDto>> HostLink(long conversationId, CnUserInput req, CancellationToken ct) => Run(async cid =>
    {
        var s = await chatnow.HostAsync(cid, conversationId, req.UserId, req.Name, ct);
        var (token, exp) = links.Create(s.Id, s.HostExternalId);
        return new HostLinkDto($"{Request.Scheme}://{Request.Host}{Request.PathBase}/host-enter?t={Uri.EscapeDataString(token)}", exp);
    });

    /// <summary>
    /// 角色機器人的 Webhook。依 botUserId 找到密鑰驗證簽章（HMAC-SHA256，時間戳記五分鐘內），驗過就回 200，處理放背景。
    /// 重送的事件（同一個 id）只處理一次。
    /// </summary>
    [HttpPost("webhook/{clientId:int}")]
    [AllowAnonymous]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> Webhook(int clientId, CancellationToken ct)
    {
        string body;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8)) body = await reader.ReadToEndAsync(ct);
        var ts = Request.Headers["X-ChatNow-Timestamp"].ToString();
        var sig = Request.Headers["X-ChatNow-Signature"].ToString();
        if (!long.TryParse(ts, out var unix) || Math.Abs((time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(unix)).TotalSeconds) > MaxSkew.TotalSeconds)
            return ApiProblem.Create(401, "stale_timestamp", "時間戳記無效或太舊");
        JsonElement root;
        try { root = JsonDocument.Parse(body).RootElement.Clone(); }
        catch (JsonException) { return ApiProblem.Create(400, "invalid_json", "不是有效的 JSON"); }
        var botUserId = root.TryGetProperty("botUserId", out var b) && b.TryGetInt32(out var bid) ? bid : 0;
        var bot = await db.ChatNowBots.AsNoTracking().FirstOrDefaultAsync(x => x.ClientId == clientId && x.BotUserId == botUserId, ct);
        var secret = bot == null ? null : secrets.Unprotect(bot.WebhookSecret);
        if (secret == null || !Verify(secret, ts, body, sig)) return ApiProblem.Create(401, "invalid_signature", "簽章不正確");
        var id = root.TryGetProperty("id", out var i) ? i.GetString() : null;
        var ev = root.TryGetProperty("event", out var e) ? e.GetString() ?? "" : "";
        if (id != null && !seen.TryGetValue("cnevt:" + clientId + ":" + id, out _))
        {
            seen.Set("cnevt:" + clientId + ":" + id, true, TimeSpan.FromMinutes(30));
            if (root.TryGetProperty("data", out var data)) worker.Enqueue(new InboundEvent(clientId, botUserId, ev, data));
        }
        return Ok();
    }

    /// <summary>ChatNow 的簽章：以密鑰對「時間戳記.原始內容」算 HMAC-SHA256，小寫十六進位，前面加 sha256=。固定時間比較。</summary>
    public static bool Verify(string secret, string timestamp, string body, string signature)
    {
        if (!signature.StartsWith("sha256=", StringComparison.Ordinal)) return false;
        byte[] actual;
        try { actual = Convert.FromHexString(signature["sha256=".Length..]); }
        catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
