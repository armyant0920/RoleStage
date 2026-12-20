using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RoleStage.Server.Engine;

/// <summary>從成品移植的文字處理（行為以成品為準）。</summary>
public static partial class TextUtil
{
    /// <summary>成品的 parseJSON：去掉程式碼圍欄，取第一個 { 到最後一個 }。</summary>
    public static JsonObject? ParseJson(string? t)
    {
        t = CodeFence().Replace(t ?? "", "");
        int a = t.IndexOf('{'), b = t.LastIndexOf('}');
        if (a < 0 || b < a) return null;
        try
        {
            return JsonNode.Parse(t[a..(b + 1)]) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex("```(?:json)?", RegexOptions.IgnoreCase)]
    private static partial Regex CodeFence();

    /// <summary>成品的 flat：把任何 JSON 值攤平成一段文字。</summary>
    public static string Flat(JsonNode? v)
    {
        switch (v)
        {
            case null:
                return "";
            case JsonValue jv:
                if (jv.TryGetValue<string>(out var s)) return s;
                if (jv.TryGetValue<bool>(out var bo)) return bo ? "true" : "false";
                if (jv.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
                return jv.ToJsonString();
            case JsonArray arr:
                return string.Join("、", arr.Select(Flat).Where(x => x.Length > 0));
            case JsonObject obj:
                return string.Join("；", obj.Select(kv =>
                {
                    var t = Flat(kv.Value);
                    return t.Length == 0 ? "" : (kv.Key.All(char.IsAsciiDigit) ? t : kv.Key + "：" + t);
                }).Where(x => x.Length > 0));
            default:
                return "";
        }
    }

    public static bool IsTrue(JsonNode? v) => v is JsonValue jv &&
        ((jv.TryGetValue<bool>(out var b) && b) || (jv.TryGetValue<string>(out var s) && s == "true"));

    /// <summary>成品的 +x：數字或可以轉成數字的字串；其他為 0。</summary>
    public static double Num(JsonNode? v)
    {
        if (v is not JsonValue jv) return 0;
        if (jv.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : 0;
        if (jv.TryGetValue<string>(out var s) && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) return x;
        if (jv.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        return 0;
    }

    /// <summary>JavaScript 的 Math.round（.5 往正無窮）。</summary>
    public static int JsRound(double v) => (int)Math.Floor(v + 0.5);

    /// <summary>JavaScript 的 String.prototype.slice(0, n)（以 UTF-16 單位計）。</summary>
    public static string Clip(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>雙字組，去掉空白與常見標點。</summary>
    public static HashSet<string> Grams(string? t)
    {
        var s = GramStrip().Replace(t ?? "", "");
        var g = new HashSet<string>();
        for (var i = 0; i < s.Length - 1; i++) g.Add(s.Substring(i, 2));
        return g;
    }

    [GeneratedRegex(@"[\s，。、！？「」…,.!?]")]
    private static partial Regex GramStrip();

    /// <summary>兩段文字是否大致相同（雙字組 Dice 係數 ≥ 0.55）。</summary>
    public static bool Similar(string a, string b)
    {
        var A = Grams(a);
        var B = Grams(b);
        if (A.Count < 3 || B.Count < 3) return a == b;
        var n = A.Count(B.Contains);
        return 2.0 * n / (A.Count + B.Count) >= 0.55;
    }

    /// <summary>
    /// 近似 Unicode 的 Extended_Pictographic（.NET 的正規表示式沒有這個屬性）：表情符號與常見的圖形符號。
    /// </summary>
    public static bool IsPictographic(int cp) =>
        cp is 0x00A9 or 0x00AE or 0x203C or 0x2049 or 0x2122 or 0x2139 or 0x24C2 or 0x2934 or 0x2935
            or 0x3030 or 0x303D or 0x3297 or 0x3299 or 0x2B50 or 0x2B55
        || cp is >= 0x2194 and <= 0x2199 || cp is >= 0x21A9 and <= 0x21AA
        || cp is >= 0x231A and <= 0x231B || cp == 0x2328 || cp == 0x23CF || cp is >= 0x23E9 and <= 0x23F3 || cp is >= 0x23F8 and <= 0x23FA
        || cp is >= 0x25AA and <= 0x25AB || cp == 0x25B6 || cp == 0x25C0 || cp is >= 0x25FB and <= 0x25FE
        || cp is >= 0x2600 and <= 0x27BF
        || cp is >= 0x2B05 and <= 0x2B07 || cp is >= 0x2B1B and <= 0x2B1C
        || cp is >= 0x1F000 and <= 0x1F0FF || cp is >= 0x1F10D and <= 0x1F10F || cp == 0x1F12F
        || cp is >= 0x1F16C and <= 0x1F171 || cp is >= 0x1F17E and <= 0x1F17F || cp == 0x1F18E || cp is >= 0x1F191 and <= 0x1F19A
        || cp is >= 0x1F1AD and <= 0x1F1E5 || cp is >= 0x1F201 and <= 0x1F20F || cp == 0x1F21A || cp == 0x1F22F
        || cp is >= 0x1F232 and <= 0x1F23A || cp is >= 0x1F23C and <= 0x1F23F || cp is >= 0x1F249 and <= 0x1F3FA
        || cp is >= 0x1F400 and <= 0x1F53D || cp is >= 0x1F546 and <= 0x1F64F || cp is >= 0x1F680 and <= 0x1F6FF
        || cp is >= 0x1F774 and <= 0x1F77F || cp is >= 0x1F7D5 and <= 0x1F7FF || cp is >= 0x1F80C and <= 0x1F80F
        || cp is >= 0x1F848 and <= 0x1F84F || cp is >= 0x1F85A and <= 0x1F85F || cp is >= 0x1F888 and <= 0x1F88F
        || cp is >= 0x1F8AE and <= 0x1F8FF || cp is >= 0x1F90C and <= 0x1F93A || cp is >= 0x1F93C and <= 0x1F945
        || cp is >= 0x1F947 and <= 0x1FAFF || cp is >= 0x1FC00 and <= 0x1FFFD;

    /// <summary>把表情符號換成空白，並收集起來。</summary>
    public static string TakePictographs(string t, ISet<string> seen)
    {
        var sb = new StringBuilder(t.Length);
        foreach (var r in t.EnumerateRunes())
        {
            if (IsPictographic(r.Value))
            {
                seen.Add(r.ToString());
                sb.Append(' ');
            }
            else
            {
                sb.Append(r.ToString());
            }
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"[A-Za-z][A-Za-z']*")]
    public static partial Regex LatinWord();

    [GeneratedRegex(@"[\s，。！？、,.!?：:；;「」『』（）()…~～—\-""'“”\d]+")]
    public static partial Regex TokenSplit();

    /// <summary>成品的 EACH_RE：請每個人都回應。</summary>
    [GeneratedRegex("所有人|每個人|每一位|每位|各位都|大家都|你們都|輪流|各自|一個一個|逐一|全部的人")]
    public static partial Regex EachRe();
}
