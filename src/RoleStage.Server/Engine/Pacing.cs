using System.Text.RegularExpressions;

namespace RoleStage.Server.Engine;

/// <summary>
/// 角色發言的節奏（不改提示，只改怎麼送出）：
/// <list type="bullet">
/// <item>每次發言最多幾則：模型回的則數超過上限時，多的併進前面；一則很長、上限又還有空間時，在句尾拆成幾則。</item>
/// <item>真人速度：依字數模擬打字時間，第一則扣掉模型思考已經花掉的時間。</item>
/// </list>
/// </summary>
public static partial class Pacing
{
    /// <summary>沒有設定時每次最多 3 則（和成品相同）。</summary>
    public const int DefaultMax = 3, MinMax = 1, MaxMax = 5;

    /// <summary>超過這個字數的一則，在上限還有空間時會拆句。</summary>
    public const int SplitOver = 40;

    /// <summary>真人速度：每秒打幾個字。</summary>
    public const double CharsPerSecond = 5;

    public static readonly TimeSpan MinTyping = TimeSpan.FromSeconds(1.2), MaxTyping = TimeSpan.FromSeconds(15);

    public static int Max(int roleSetting) => roleSetting <= 0 ? DefaultMax : Math.Clamp(roleSetting, MinMax, MaxMax);

    [GeneratedRegex(@"(?<=[。！？!?；;…\n])")]
    private static partial Regex SentenceEnd();

    private sealed record Unit(string Text, int From);

    /// <summary>
    /// 把模型回的幾則整理成最多 max 則：長的先在句尾拆開，再把最短的相鄰兩段合併，直到不超過上限。
    /// 順序不變；同一則拆出來的直接接回去，不同則之間換行。
    /// </summary>
    public static List<string> Shape(IReadOnlyList<string> messages, int max)
    {
        max = Math.Clamp(max, MinMax, MaxMax);
        var units = new List<Unit>();
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i].Trim();
            if (m.Length == 0) continue;
            if (m.Length > SplitOver && messages.Count < max)
            {
                foreach (var part in SentenceEnd().Split(m).Select(x => x.Trim()).Where(x => x.Length > 0)) units.Add(new Unit(part, i));
            }
            else
            {
                units.Add(new Unit(m, i));
            }
        }
        while (units.Count > max)
        {
            var best = 0;
            for (var k = 1; k < units.Count - 1; k++)
                if (units[k].Text.Length + units[k + 1].Text.Length <= units[best].Text.Length + units[best + 1].Text.Length) best = k;
            var a = units[best];
            var b = units[best + 1];
            units[best] = new Unit(a.Text + (a.From == b.From ? "" : "\n") + b.Text, a.From);
            units.RemoveAt(best + 1);
        }
        return units.Select(u => u.Text).ToList();
    }

    /// <summary>真人速度打完這段字要多久（每秒約 5 字，上下浮動兩成，1.2 到 15 秒之間）。</summary>
    public static TimeSpan Typing(string text, Random rnd)
    {
        var ms = text.Length / CharsPerSecond * 1000 * (0.8 + rnd.NextDouble() * 0.4);
        return TimeSpan.FromMilliseconds(Math.Clamp(ms, MinTyping.TotalMilliseconds, MaxTyping.TotalMilliseconds));
    }
}
