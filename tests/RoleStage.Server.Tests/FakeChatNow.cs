using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoleStage.Server.Tests;

/// <summary>
/// 假的 ChatNow：記下機器人送出的訊息（clientMessageId 相同只建一則，和 ChatNow 一樣），
/// 提供成員名單與補齊用的訊息，也可以指定接下來的回應狀態（例如 429、404）。
/// 權杖格式 "cnb_{機器人編號}"，用來分辨是哪個機器人送的。
/// </summary>
public sealed class FakeChatNow
{
    public sealed record Sent(int BotUserId, long ConversationId, string Content, string ClientMessageId, int[] Mentions, long MessageId);

    public ConcurrentQueue<Sent> Messages { get; } = new();
    public ConcurrentQueue<string> Bodies { get; } = new();
    /// <summary>機器人送出的「正在輸入」。</summary>
    public ConcurrentQueue<(int BotUserId, long ConversationId)> Typing { get; } = new();
    /// <summary>對話 → 成員（userId, displayName, isBot）。</summary>
    public ConcurrentDictionary<long, List<(int Id, string Name, bool IsBot)>> Members { get; } = new();
    /// <summary>對話 → 補齊時回傳的訊息（JSON 物件）。</summary>
    public ConcurrentDictionary<long, List<JsonObject>> History { get; } = new();
    /// <summary>對話的類型與名稱（自動開場時讀）；私訊另外記對方。</summary>
    public ConcurrentDictionary<long, (string Type, string Name, int? OtherId, string? OtherName)> Conversations { get; } = new();
    /// <summary>群組 → 擁有者。</summary>
    public ConcurrentDictionary<long, int> Owners { get; } = new();
    /// <summary>機器人推進的已讀位置。</summary>
    public ConcurrentQueue<(int BotUserId, long ConversationId, long MessageId)> Reads { get; } = new();
    /// <summary>機器人回報的在線狀態（依序）。</summary>
    public ConcurrentQueue<(int BotUserId, bool Online)> Presence { get; } = new();
    /// <summary>接下來送訊息時要回的狀態碼（用完就正常）。</summary>
    public ConcurrentQueue<HttpStatusCode> NextSendStatus { get; } = new();
    private long _nextId = 9000;

    public static string Token(int botUserId) => "cnb_" + botUserId;

    public HttpMessageHandler Handler() => new H(this);

    private sealed class H(FakeChatNow f) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var bot = int.Parse(req.Headers.Authorization!.Parameter!["cnb_".Length..]);
            var path = req.RequestUri!.AbsolutePath;
            var parts = path.Trim('/').Split('/');
            if (parts[1] == "me" && parts[2] == "presence")
            {
                var online = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!["online"]!.GetValue<bool>();
                f.Presence.Enqueue((bot, online));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            var conv = long.Parse(parts[2]);
            if (req.Method == HttpMethod.Get && parts.Length == 3)
            {
                if (!f.Conversations.TryGetValue(conv, out var c)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var other = c.OtherId is int oid ? new { id = oid, userName = "u" + oid, displayName = c.OtherName, isBot = false } : null;
                return Json(new { id = conv, type = c.Type, name = c.Name, otherUser = other });
            }
            if (req.Method == HttpMethod.Post && parts[3] == "messages")
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                f.Bodies.Enqueue(body);
                if (f.NextSendStatus.TryDequeue(out var st))
                {
                    var r = new HttpResponseMessage(st) { Content = new StringContent("{\"title\":\"假的錯誤\"}", Encoding.UTF8, "application/problem+json") };
                    if ((int)st == 429) r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                    return r;
                }
                var j = JsonNode.Parse(body)!;
                var cid = j["clientMessageId"]!.GetValue<string>();
                var old = f.Messages.FirstOrDefault(m => m.ClientMessageId == cid && m.BotUserId == bot);
                var id = old?.MessageId ?? Interlocked.Increment(ref f._nextId);
                if (old == null) f.Messages.Enqueue(new Sent(bot, conv, j["content"]!.GetValue<string>(), cid, j["mentionedUserIds"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray(), id));
                return Json(new { id, conversationId = conv, senderId = bot, senderName = "bot", kind = "Text", content = j["content"]!.GetValue<string>(), deleted = false });
            }
            if (req.Method == HttpMethod.Post && parts[3] == "read")
            {
                f.Reads.Enqueue((bot, conv, JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!["messageId"]!.GetValue<long>()));
                return Json(new { lastReadMessageId = 0 });
            }
            if (req.Method == HttpMethod.Post && parts[3] == "typing")
            {
                f.Typing.Enqueue((bot, conv));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (req.Method == HttpMethod.Get && parts[3] == "members")
            {
                var ms = f.Members.GetValueOrDefault(conv) ?? [];
                return Json(ms.Select(m => new { user = new { id = m.Id, userName = "u" + m.Id, displayName = m.Name, isBot = m.IsBot, online = false }, role = f.Owners.TryGetValue(conv, out var o) && o == m.Id ? "Owner" : "Member" }));
            }
            if (req.Method == HttpMethod.Get && parts[3] == "messages")
            {
                var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
                var after = long.Parse(q["after"] ?? "0");
                var items = (f.History.GetValueOrDefault(conv) ?? []).Where(m => m["id"]!.GetValue<long>() > after).OrderBy(m => m["id"]!.GetValue<long>()).ToList();
                return Json(new { items, hasMore = false });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object o) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
        };
    }
}
