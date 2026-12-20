using System.Text.Json.Nodes;

namespace RoleStage.Server.Engine;

public sealed record SelfCheckResult(int P, string View, string Need);

/// <summary>一個角色這次的回覆（成品 askRole 的傳回值）。</summary>
public sealed class RoleReply
{
    public int RoleId { get; init; }
    public int Urgency { get; set; }
    public List<string> Messages { get; set; } = [];
    public string Thought { get; init; } = "";
    public SelfCheckResult? SelfCheck { get; init; }
    public string AddressedTo { get; init; } = "";
    public bool Finished { get; init; }
    public string YieldTo { get; init; } = "";
    public string ExpectReply { get; init; } = "";
    /// <summary>旁觀的場次：這個角色覺得對話可以告一段落了。</summary>
    public bool WrapUp { get; init; }
    /// <summary>回覆不是有效的 JSON。</summary>
    public bool Bad { get; init; }
    public Exception? Error { get; init; }
    public string ErrorCode => Error is Ai.AiException a ? a.Code : Error != null ? "error" : "";

    /// <summary>照成品的規則解析並清理回覆。</summary>
    public static RoleReply Parse(int roleId, string raw, bool nudge, bool hasBrief, bool spectate = false)
    {
        var j = TextUtil.ParseJson(raw);
        var msgs = j?["messages"] is JsonArray arr
            ? arr.Where(x => x is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0)
                .Select(x => TextUtil.Clip(x!.GetValue<string>().Trim(), 1500)).Take(3).ToList()
            : [];
        var urg = Math.Max(0, Math.Min(10, TextUtil.JsRound(TextUtil.Num(j?["urgency"]))));
        if (msgs.Count == 0) urg = 0;
        if (urg == 0 && !nudge) msgs = [];
        var thought = j?["thought"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? TextUtil.Clip(ts.Trim(), 400) : "";
        SelfCheckResult? sc = null;
        if (hasBrief && j?["selfCheck"] is JsonObject so)
        {
            var view = TextUtil.Flat(so["view"]).Trim();
            if (view.Length > 0)
                sc = new SelfCheckResult(Math.Max(0, Math.Min(100, TextUtil.JsRound(TextUtil.Num(so["progress"])))),
                    TextUtil.Clip(view, 300), TextUtil.Clip(TextUtil.Flat(so["need"]).Trim(), 200));
        }
        return new RoleReply
        {
            RoleId = roleId,
            Urgency = urg,
            Messages = msgs,
            Thought = thought,
            SelfCheck = sc,
            ExpectReply = j != null && msgs.Count > 0 ? TextUtil.Clip(TextUtil.Flat(j["expectReply"]).Trim(), 40) : "",
            AddressedTo = j != null ? TextUtil.Clip(TextUtil.Flat(j["addressedTo"]).Trim(), 40) : "",
            Finished = j != null && TextUtil.IsTrue(j["finished"]),
            YieldTo = j != null ? TextUtil.Clip(TextUtil.Flat(j["yieldTo"]).Trim(), 40) : "",
            Bad = j == null,
            WrapUp = spectate && j?["wrapUp"] is JsonValue wv && wv.TryGetValue<bool>(out var w) && w,
        };
    }

    public string Summary()
        => Error != null ? "錯誤：" + ErrorCode
            : Bad ? "回覆不是有效的 JSON"
            : Messages.Count > 0 ? $"想發言（意願 {Urgency}）" : "不發言";
}
