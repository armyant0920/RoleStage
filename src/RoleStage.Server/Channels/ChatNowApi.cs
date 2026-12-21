using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RoleStage.Server.Channels;

/// <summary>ChatNow 的訊息（只取 RoleStage 用得到的欄位）。</summary>
public sealed record CnMessage(long Id, int ConversationId, int SenderId, string SenderName, string Kind, string? Content, bool Deleted,
    DateTime? EditedAt, List<CnAttachment>? Attachments);

public sealed record CnAttachment(long Id, string Name, bool IsImage);

public sealed record CnUser(int Id, string UserName, string DisplayName, bool IsBot);

public sealed record CnMember(CnUser User, string Role);

/// <summary>對話（Type 是 Direct 或 Group；私訊的 OtherUser 是對方）。</summary>
public sealed record CnConversation(long Id, string Type, string Name, CnUser? OtherUser);

public sealed record CnMessagePage(List<CnMessage> Items, bool HasMore);

/// <summary>送出結果：成功時有訊息編號；失敗時 Retry 表示稍後可以重試（連不上、429、5xx），否則是永久失敗。</summary>
public sealed record CnSendResult(long? MessageId, bool Retry, TimeSpan? RetryAfter, string? Error);

/// <summary>
/// 以角色機器人的權杖呼叫 ChatNow 的公開 REST API（見 ChatNow 的 docs/API.md）。
/// 只用到：在群組發言、成員名單、補齊訊息。
/// </summary>
public sealed class ChatNowApi(IHttpClientFactory http)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private HttpClient Client(string baseUrl, string token)
    {
        var c = http.CreateClient("chatnow");
        c.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    /// <summary>以機器人身分在對話中發言。clientMessageId 相同時 ChatNow 只會建立一則訊息，所以可以放心重試。</summary>
    public async Task<CnSendResult> SendAsync(string baseUrl, string token, long conversationId, string content, string clientMessageId,
        IReadOnlyCollection<int> mentions, CancellationToken ct)
    {
        try
        {
            using var c = Client(baseUrl, token);
            using var r = await c.PostAsJsonAsync($"api/conversations/{conversationId}/messages",
                new { content, clientMessageId, mentionedUserIds = mentions }, Json, ct);
            if (r.IsSuccessStatusCode)
            {
                var m = await r.Content.ReadFromJsonAsync<CnMessage>(Json, ct);
                return new CnSendResult(m?.Id, false, null, null);
            }
            var retryAfter = r.Headers.RetryAfter?.Delta;
            var body = await SafeBody(r, ct);
            return (int)r.StatusCode is 429 or >= 500 or 408
                ? new CnSendResult(null, true, retryAfter, "ChatNow 回應 " + (int)r.StatusCode)
                : new CnSendResult(null, false, null, "ChatNow 回應 " + (int)r.StatusCode + (body.Length > 0 ? "：" + body : ""));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new CnSendResult(null, true, null, "連不上 ChatNow：" + e.Message);
        }
    }

    /// <summary>讓群組顯示機器人「正在輸入…」（ChatNow 的 POST /api/conversations/{id}/typing）。舊版 ChatNow 沒有這個 API 時略過。</summary>
    public async Task TypingAsync(string baseUrl, string token, long conversationId, CancellationToken ct)
    {
        try
        {
            using var c = Client(baseUrl, token);
            using var r = await c.PostAsync($"api/conversations/{conversationId}/typing", null, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
    }

    /// <summary>把已讀位置推進到這則訊息（ChatNow 顯示「已讀」）。失敗就算了。</summary>
    public async Task ReadAsync(string baseUrl, string token, long conversationId, long messageId, CancellationToken ct)
    {
        try
        {
            using var c = Client(baseUrl, token);
            using var r = await c.PostAsJsonAsync($"api/conversations/{conversationId}/read", new { messageId }, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
    }

    /// <summary>對話的基本資料（機器人是成員才拿得到）。</summary>
    public async Task<CnConversation?> ConversationAsync(string baseUrl, string token, long conversationId, CancellationToken ct)
    {
        try
        {
            using var c = Client(baseUrl, token);
            using var r = await c.GetAsync($"api/conversations/{conversationId}", ct);
            return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<CnConversation>(Json, ct) : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>機器人回報在線或離線（ChatNow 維持在線 3 分鐘，要持續在線就在期限內再回報）。失敗就算了。</summary>
    public async Task<bool> PresenceAsync(string baseUrl, string token, bool online, CancellationToken ct)
    {
        try
        {
            using var c = Client(baseUrl, token);
            using var r = await c.PutAsJsonAsync("api/me/presence", new { online }, ct);
            return r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<List<CnMember>?> MembersAsync(string baseUrl, string token, long conversationId, CancellationToken ct)
    {
        try
        {
            using var c = Client(baseUrl, token);
            using var r = await c.GetAsync($"api/conversations/{conversationId}/members", ct);
            return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<List<CnMember>>(Json, ct) : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>某則訊息之後的訊息（由舊到新）。機器人加入群組前的訊息看不到。</summary>
    public async Task<CnMessagePage?> MessagesAfterAsync(string baseUrl, string token, long conversationId, long after, CancellationToken ct)
    {
        try
        {
            using var c = Client(baseUrl, token);
            using var r = await c.GetAsync($"api/conversations/{conversationId}/messages?after={after}&limit=100", ct);
            return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<CnMessagePage>(Json, ct) : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<string> SafeBody(HttpResponseMessage r, CancellationToken ct)
    {
        try
        {
            var t = await r.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(t);
            return doc.RootElement.TryGetProperty("title", out var x) ? x.GetString() ?? "" : "";
        }
        catch (Exception) { return ""; }
    }

    public static bool IsNotFoundOrForbidden(HttpStatusCode c) => c is HttpStatusCode.NotFound or HttpStatusCode.Forbidden;
}
