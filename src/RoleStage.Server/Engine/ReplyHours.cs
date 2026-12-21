using System.Text.RegularExpressions;

namespace RoleStage.Server.Engine;

/// <summary>
/// 角色的回覆時段（只用在接到聊天群組的場次）：時段外角色顯示離線、不回話；時段開始時，最後一則是真人說的話就接著回。
/// 格式：一行（或用分號隔開）一段，「星期 時間-時間」，例如
/// <c>一至五 09:00-12:00 13:30-18:00</c>、<c>六日 10:00-22:00</c>、<c>23:00-01:30</c>（沒寫星期是每天；結束早於開始表示跨過午夜）。
/// 空白表示隨時都會回。時間是 <see cref="EngineOptions.TimeZone"/> 的當地時間。
/// </summary>
public static partial class ReplyHours
{
    public const int MaxLength = 300;

    /// <summary>一段時段：星期（0 是週日）與一天中的分鐘數 [From, To)。To 小於等於 From 表示跨過午夜。</summary>
    public sealed record Window(bool[] Days, int From, int To);

    private const string DayChars = "日一二三四五六";

    [GeneratedRegex(@"^(?<days>[日天一二三四五六至到~\-、,，\s]*?)\s*(?<times>(\d{1,2}:\d{2}\s*[-~到至]\s*\d{1,2}:\d{2}\s*)+)$")]
    private static partial Regex Line();

    [GeneratedRegex(@"(\d{1,2}):(\d{2})\s*[-~到至]\s*(\d{1,2}):(\d{2})")]
    private static partial Regex Range();

    /// <summary>解析設定；格式不對時 error 說明哪一段有問題。</summary>
    public static List<Window> Parse(string? text, out string? error)
    {
        error = null;
        var list = new List<Window>();
        foreach (var raw in (text ?? "").Split(new[] { '\n', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Line().Match(raw);
            if (!m.Success)
            {
                error = "看不懂「" + raw + "」，請寫成像「一至五 09:00-18:00」";
                return [];
            }
            var days = ParseDays(m.Groups["days"].Value.Trim());
            if (days == null)
            {
                error = "「" + raw + "」的星期看不懂，請用一二三四五六日，例如「一至五」或「六日」";
                return [];
            }
            foreach (Match r in Range().Matches(m.Groups["times"].Value))
            {
                int h1 = int.Parse(r.Groups[1].Value), m1 = int.Parse(r.Groups[2].Value), h2 = int.Parse(r.Groups[3].Value), m2 = int.Parse(r.Groups[4].Value);
                if (h1 > 24 || h2 > 24 || m1 > 59 || m2 > 59 || (h1 == 24 && m1 > 0) || (h2 == 24 && m2 > 0))
                {
                    error = "「" + r.Value + "」不是正確的時間";
                    return [];
                }
                var from = h1 * 60 + m1;
                var to = h2 * 60 + m2;
                if (from == to)
                {
                    error = "「" + r.Value + "」的開始和結束相同";
                    return [];
                }
                list.Add(new Window(days, from, to));
            }
        }
        return list;
    }

    private static bool[]? ParseDays(string s)
    {
        var days = new bool[7];
        if (s.Length == 0)
        {
            Array.Fill(days, true);
            return days;
        }
        s = s.Replace('天', '日');
        var parts = Regex.Split(s, @"[、,，\s]+").Where(p => p.Length > 0);
        foreach (var p in parts)
        {
            var range = Regex.Match(p, @"^([日一二三四五六])[至到~\-]([日一二三四五六])$");
            if (range.Success)
            {
                // 「一至日」：日當成 7
                int a = DayChars.IndexOf(range.Groups[1].Value[0]), b = DayChars.IndexOf(range.Groups[2].Value[0]);
                if (a == 0) a = 7;
                if (b == 0) b = 7;
                if (b < a) return null;
                for (var d = a; d <= b; d++) days[d % 7] = true;
                continue;
            }
            foreach (var ch in p)
            {
                var i = DayChars.IndexOf(ch);
                if (i < 0) return null;
                days[i] = true;
            }
        }
        return days;
    }

    /// <summary>這個當地時間在不在時段內。沒有設定（空白）一律在。</summary>
    public static bool IsOpen(IReadOnlyList<Window> windows, DateTime local)
    {
        if (windows.Count == 0) return true;
        var minute = local.Hour * 60 + local.Minute;
        var today = (int)local.DayOfWeek;
        var yesterday = (today + 6) % 7;
        foreach (var w in windows)
        {
            if (w.To > w.From)
            {
                if (w.Days[today] && minute >= w.From && minute < w.To) return true;
            }
            else
            {
                // 跨過午夜：開始那天的晚上，或隔天的凌晨
                if (w.Days[today] && minute >= w.From) return true;
                if (w.Days[yesterday] && minute < w.To) return true;
            }
        }
        return false;
    }

    /// <summary>設定的文字在這個 UTC 時間是否在時段內（格式錯誤當成沒設定）。</summary>
    public static bool IsOpen(string? text, DateTime utc, TimeZoneInfo zone)
        => IsOpen(Parse(text, out _), TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), zone));

    /// <summary>設定的時區（找不到就用伺服器的時區）。</summary>
    public static TimeZoneInfo Zone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Local;
    }
}
