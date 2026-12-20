using System.Text.RegularExpressions;

namespace RoleStage.Server.Engine;

/// <summary>
/// 角色的提示組裝，從成品（claudeartifactrepo apps/multi-role-chat，buildPrompt 等函式）移植。
/// 只有一位真人時，文字與成品逐字相同；多位真人是 RoleStage 新增的寫法。
/// 這裡決定每個角色看得到什麼：改動時隔離測試必須全綠。
/// </summary>
public static class PromptBuilder
{
    public const int TranscriptWindow = 40;

    // ---- 成品的 lineOf / transcript ----

    /// <summary>成品的 imgRef：沒有隨附圖片的提示（例如目標判定）寫〔圖片〕；有隨附的寫第幾張，沒附上的註明。</summary>
    public static string ImgRef(long id, Att? att) => att == null ? "〔圖片〕" : att.Map.TryGetValue(id, out var n) ? "〔圖片 #" + n + "〕" : "〔圖片，未附上〕";

    private static string ImgTag(SMsg m, Att? att) => m.Images.Length > 0 ? " " + string.Concat(m.Images.Select(x => ImgRef(x, att))) : "";

    public static string LineOf(StageSnapshot s, SMsg m, int? selfId, Att? att = null)
    {
        string Label() => m.IsSys ? (m.IsNarr ? "旁白" : "系統")
            : m.IsHuman ? s.HumanName(m)
            : m.Name + (m.RoleId == selfId ? "（你）" : "");
        if (m.Retracted) return "[" + Label() + "] （收回了一則訊息）";
        if (m.IsSys) return (m.IsNarr ? "[旁白] " : "[系統] ") + m.Text;
        if (m.IsHuman) return "[" + s.HumanName(m) + "] " + m.Text + ImgTag(m, att);
        return "[" + m.Name + (m.RoleId == selfId ? "（你）" : "") + "] " + m.Text;
    }

    public static IEnumerable<SMsg> Public(StageSnapshot s) => s.Messages.Where(m => !m.HostOnly);

    public static string Transcript(StageSnapshot s, int? selfId, int n = TranscriptWindow, Att? att = null)
    {
        var pub = Public(s).ToList();
        var lines = pub.Skip(Math.Max(0, pub.Count - n)).Select(m => LineOf(s, m, selfId, att)).ToList();
        return lines.Count > 0 ? string.Join("\n", lines) : "（尚無訊息）";
    }

    // ---- 資料 ----

    public static IEnumerable<SDoc> VisibleDocs(StageSnapshot s, int roleId)
        => s.Docs.Where(d => (d.Text.Trim().Length > 0 || d.Images.Length > 0) && (d.All || d.Vis.Contains(roleId)));

    public static string ClipDoc(string t) => t.Length <= 8000 ? t : t[..8000] + "\n……（以下省略 " + (t.Length - 8000) + " 字）";

    public static List<string> DocsBlock(StageSnapshot s, int roleId, Att? att = null)
    {
        var ds = VisibleDocs(s, roleId).ToList();
        if (ds.Count == 0) return [];
        var o = new List<string> { "【你手上的資料】" };
        o.AddRange(ds.Select(d => "《" + (d.Title.Length > 0 ? d.Title : "資料") + "》" + (d.Text.Trim().Length > 0 ? "\n" + ClipDoc(d.Text.Trim()) : "")
            + (d.Images.Length > 0 ? "\n附圖：" + string.Concat(d.Images.Select(x => ImgRef(x, att))) : "")));
        o.Add("");
        return o;
    }

    // ---- 私有區塊 ----

    public static SSelf? LastSelf(StageSnapshot s, int roleId) => s.SelfChecks.LastOrDefault(x => x.RoleId == roleId);

    public static List<string> PrivLines(StageSnapshot s, SRole role)
    {
        var b = role.Brief.Trim();
        var sc = b.Length > 0 ? LastSelf(s, role.Id) : null;
        var o = new List<string>
        {
            "【你的私有設定】",
            "名字：" + role.Name,
            "人格與背景：" + (role.Persona.Length > 0 ? role.Persona : "（未設定）"),
            "知識與技能：" + (role.Skills.Length > 0 ? role.Skills : "（未設定）"),
            "記憶：" + (role.Memory.Length > 0 ? role.Memory : "（無）"),
            "發言習慣：" + (role.Style.Length > 0 ? role.Style : "（未設定）"),
        };
        if (b.Length > 0) o.Add("這個場景中只有你知道的交代：" + b);
        if (sc != null) o.Add("你上次對這份交代的自評：進度 " + sc.P + "%；判斷：" + sc.View + (sc.Need.Length > 0 ? "；還缺：" + sc.Need : ""));
        if (role.Whispers.Length > 0) o.Add("你此刻特別想做的事（只有你知道，用你自己的方式決定怎麼做）：" + string.Join("；", role.Whispers));
        o.Add("");
        return o;
    }

    public static List<string> SeenRetracted(StageSnapshot s, int roleId)
    {
        var pub = Public(s).ToList();
        var recent = pub.Skip(Math.Max(0, pub.Count - 60)).ToHashSet();
        var ms = pub.Where(m => m.Retracted && recent.Contains(m) && m.RetractSeenBy.Contains(roleId)).ToList();
        ms = ms.Skip(Math.Max(0, ms.Count - 3)).ToList();
        if (ms.Count == 0) return [];
        string Who(SMsg m) => m.IsHuman ? s.HumanName(m) : m.IsSys ? "旁白" : m.Name;
        var o = new List<string> { "【被收回的訊息】（對方收回前你看到了內容；收回後才來的人看不到）" };
        o.AddRange(ms.Select(m => "- " + Who(m) + " 收回了：「" + TextUtil.Clip(m.Text, 300) + "」"));
        o.Add("");
        return o;
    }

    public static List<string> OwnThoughts(StageSnapshot s, int roleId, int n)
    {
        var ts = s.Thoughts.Where(t => t.RoleId == roleId).ToList();
        ts = ts.Skip(Math.Max(0, ts.Count - n)).ToList();
        if (ts.Count == 0) return [];
        var o = new List<string> { "【你之前的內心想法】（只有你知道。這些已經想過，不用再寫一次；處理過或不再重要的就放下）" };
        o.AddRange(ts.Select(t => "- " + t.Text));
        o.Add("");
        return o;
    }

    // ---- 場景 ----

    public static TimeSpan? TimeLeft(StageSnapshot s)
        => s.LimitMinutes > 0 && s.StartedAt != null
            ? TimeSpan.FromTicks(Math.Max(0, (s.StartedAt.Value.AddMinutes(s.LimitMinutes) - s.Now).Ticks))
            : null;

    public static List<string> SceneLines(StageSnapshot s, SRole role)
    {
        var others = s.Roles.Where(r => r.Id != role.Id).Select(r => r.Name).ToList();
        var left = TimeLeft(s);
        if (s.Spectate)
        {
            // 主持方旁觀：沒有真人在場，主持方的稱呼與身分不送給角色
            var so = new List<string>
            {
                "【聊天室】" + s.Name, "場景與背景：" + (s.Topic.Length > 0 ? s.Topic : "（無）"),
                "在場者：" + (others.Count > 0 ? string.Join("、", others) + "，和你" : "只有你"),
                "這個場景裡沒有真人參與者，在場的只有上面列出的人。面板上的「旁白」是場景裡發生的事或背景描述，不是任何在場者說的話。",
                "你記憶裡提到的人不一定在場，在場的是上面列出的人。",
            };
            if (left != null) so.Add("時間：這場討論限時 " + s.LimitMinutes + " 分鐘，還剩約 " + (int)Math.Ceiling(left.Value.TotalMinutes) + " 分鐘。");
            so.Add("");
            return so;
        }
        var humans = s.Humans.Where(h => h.Present && h.Name.Length > 0).ToList();
        var o = new List<string> { "【聊天室】" + s.Name, "場景與背景：" + (s.Topic.Length > 0 ? s.Topic : "（無）") };
        if (humans.Count <= 1)
        {
            var h = humans.FirstOrDefault();
            var label = h?.Name ?? "主持人";
            o.Add("使用者在這個場景中是「" + label + "」" + (h is { Identity.Length: > 0 } ? "：" + h.Identity : ""));
            o.Add("在場者：" + label + "（真人）" + (others.Count > 0 ? "、" + string.Join("、", others) : ""));
        }
        else
        {
            o.Add("真人參與者：" + string.Join("、", humans.Select(h => "「" + h.Name + "」" + (h.Identity.Length > 0 ? "（" + h.Identity + "）" : ""))));
            o.Add("在場者：" + string.Join("、", humans.Select(h => h.Name + "（真人）")) + (others.Count > 0 ? "、" + string.Join("、", others) : ""));
        }
        o.Add("你記憶裡提到的人不一定在場，在場的是上面列出的人；真人叫什麼、怎麼稱呼，以他自己在面板上說的為準。");
        if (left != null) o.Add("時間：這場討論限時 " + s.LimitMinutes + " 分鐘，還剩約 " + (int)Math.Ceiling(left.Value.TotalMinutes) + " 分鐘。");
        o.Add("");
        return o;
    }

    // ---- 發言現況 ----

    /// <summary>成品的 turnsBy：連續同一人的訊息合成一輪。</summary>
    public static List<(string Who, string Text)> TurnsBy(StageSnapshot s)
    {
        var turns = new List<(string Who, string Text)>();
        string? prev = null;
        foreach (var m in s.Messages)
        {
            if (m.HostOnly || (m.IsSys && !m.IsNarr)) continue;
            var w = m.IsNarr ? "narr" : m.Who;
            if (w == prev) turns[^1] = (w, turns[^1].Text + "\n" + m.Text);
            else turns.Add((w, m.Text));
            prev = w;
        }
        return turns;
    }

    /// <summary>成品的 streakOf：最近一段是不是同一個角色一直在和真人一來一往。</summary>
    public static (string? Who, int N) StreakOf(StageSnapshot s)
    {
        var turns = new List<string>();
        string? prev = null;
        foreach (var m in s.Messages)
        {
            if (m.HostOnly || (m.IsSys && !m.IsNarr)) continue;
            var w = m.IsSys ? "sys" : m.Who;
            if (w != prev) { turns.Add(w); prev = w; }
        }
        string? who = null;
        var n = 0;
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var w = turns[i];
            if (w.StartsWith('h')) continue;
            if (w == "sys") break;
            who ??= w;
            if (w != who) break;
            n++;
        }
        return (who, n);
    }

    /// <summary>成品的 ownRepeats：這個角色最近一再重複的字詞（口頭禪）。</summary>
    public static (int N, List<(string Key, int Count)> Hits) OwnRepeats(StageSnapshot s, int roleId)
    {
        var self = "r" + roleId;
        var all = TurnsBy(s);
        var mine = all.Where(x => x.Who == self).Select(x => x.Text).ToList();
        var last = mine.Skip(Math.Max(0, mine.Count - 6)).ToList();
        if (last.Count < 4) return (last.Count, []);
        var oth = all.Where(x => x.Who != self).Select(x => x.Text).ToList();
        var others = oth.Skip(Math.Max(0, oth.Count - 12)).ToList();
        var need = Math.Max(3, (int)Math.Ceiling(last.Count / 2.0));
        var names = s.Roles.SelectMany(r => new[] { r.Name }.Concat(r.Aliases))
            .Concat(s.HumanLabels()).Append("主持人")
            .Where(n => n.Length >= 2).ToList();
        var nameRe = names.Count > 0 ? new Regex(string.Join("|", names.Select(Regex.Escape)), RegexOptions.IgnoreCase) : null;

        HashSet<string> Toks(string t)
        {
            var seen = new HashSet<string>();
            if (nameRe != null) t = nameRe.Replace(t, " ");
            t = TextUtil.TakePictographs(t, seen);
            t = TextUtil.LatinWord().Replace(t, m =>
            {
                if (m.Value.Length >= 2) seen.Add(m.Value.ToLowerInvariant());
                return " ";
            });
            foreach (var seg in TextUtil.TokenSplit().Split(t))
                for (var L = 3; L <= 10; L++)
                    for (var i = 0; i + L <= seg.Length; i++)
                        seen.Add(seg.Substring(i, L));
            return seen;
        }

        // 保持第一次出現的順序（成品用 Map，排序同分時依插入順序）
        var order = new List<string>();
        var cnt = new Dictionary<string, int>();
        foreach (var t in last)
            foreach (var k in Toks(t))
            {
                if (!cnt.TryGetValue(k, out var c)) order.Add(k);
                cnt[k] = c + 1;
            }
        var oc = new Dictionary<string, int>();
        foreach (var t in others)
            foreach (var k in Toks(t))
                oc[k] = oc.GetValueOrDefault(k) + 1;
        var topic = s.Topic.ToLowerInvariant();
        var shared = Math.Max(2, (int)Math.Ceiling(others.Count / 3.0));
        var hits = order.Select(k => (Key: k, Count: cnt[k]))
            .Where(x => x.Count >= need && !topic.Contains(x.Key, StringComparison.Ordinal) && oc.GetValueOrDefault(x.Key) < shared).ToList();
        hits = hits.Where(x => !hits.Any(y => y.Key != x.Key && y.Key.Contains(x.Key, StringComparison.Ordinal) && y.Count >= x.Count)).ToList();
        return (last.Count, hits.OrderByDescending(x => x.Count).ThenByDescending(x => x.Key.Length).Take(3).ToList());
    }

    public static SMsg? LastHumanMsg(StageSnapshot s) => s.Messages.LastOrDefault(m => !m.HostOnly && m.IsHuman);

    public static bool ToAllMsg(SMsg? m) => m != null && m.IsHuman && TextUtil.EachRe().IsMatch(m.Text);

    public static bool SpokeSince(StageSnapshot s, SMsg m, int roleId)
    {
        var i = s.Messages.FindIndex(x => x.Id == m.Id);
        return i >= 0 && s.Messages.Skip(i + 1).Any(x => x.Kind == Data.Entities.MessageKind.Role && x.RoleId == roleId);
    }

    /// <summary>成品的 isHostRef：這段文字是不是指真人。</summary>
    public static bool IsHumanRef(StageSnapshot s, string? t)
    {
        t ??= "";
        return t.Length > 0 && (s.HumanLabels().Any(n => t.Contains(n, StringComparison.Ordinal)) || t.Contains("主持人") || t.Contains("使用者"));
    }

    private static string Dur(TimeSpan d) => d.TotalMilliseconds < 3600000 ? Math.Round(d.TotalMinutes, MidpointRounding.AwayFromZero) + " 分鐘"
        : d.TotalMilliseconds < 172800000 ? Math.Round(d.TotalHours, MidpointRounding.AwayFromZero) + " 小時"
        : Math.Round(d.TotalDays, MidpointRounding.AwayFromZero) + " 天";

    public static List<string> FloorLines(StageSnapshot s, SRole role)
    {
        var pub = s.Messages.Where(m => !m.HostOnly && !m.IsSys).ToList();
        var order = new List<string>();
        var cnt = new Dictionary<string, int>();
        for (var i = 0; i < pub.Count; i++)
        {
            var m = pub[i];
            if (i > 0 && pub[i - 1].Who == m.Who) continue;
            var k = m.IsHuman ? s.HumanName(m) + "（真人）" : m.RoleId == role.Id ? role.Name + "（你）" : m.Name;
            if (!cnt.ContainsKey(k)) order.Add(k);
            cnt[k] = cnt.GetValueOrDefault(k) + 1;
        }
        var o = new List<string>
        {
            "【發言現況】（程式整理的事實，給你判斷用，不是規定）",
            "這場到目前為止各人開口幾次（一次連發好幾則算一次）：" + (order.Count > 0 ? string.Join("、", order.Select(k => k + " " + cnt[k] + " 次")) : "還沒有人發言"),
        };
        var hands = s.Hands.Where(id => id != role.Id).Select(id => s.Role(id)).Where(r => r != null).Select(r => r!.Name).ToList();
        if (hands.Count > 0) o.Add("上一輪也想開口、但沒輪到的人：" + string.Join("、", hands));
        var quiet = s.Roles.Where(x => x.Id != role.Id && !pub.Any(m => m.Kind == Data.Entities.MessageKind.Role && m.RoleId == x.Id)).Select(x => x.Name).ToList();
        if (quiet.Count > 0) o.Add("這場還沒開口過的人：" + string.Join("、", quiet));
        var p2 = s.Messages.Where(m => !m.HostOnly && !(m.IsSys && !m.IsNarr)).ToList();
        var a = p2.LastOrDefault();
        var b = p2.Count >= 2 ? p2[^2] : null;
        if (a != null && s.Now - a.At >= TimeSpan.FromMinutes(30)) o.Add("距離面板上最後一則訊息已經過了 " + Dur(s.Now - a.At) + "。");
        else if (a != null && b != null && a.At - b.At >= TimeSpan.FromMinutes(30)) o.Add("面板上最後一則和前一則之間隔了 " + Dur(a.At - b.At) + "。");
        var rep = OwnRepeats(s, role.Id);
        if (rep.Hits.Count > 0)
            o.Add("你最近 " + rep.N + " 次開口裡一再出現：" + string.Join("、", rep.Hits.Select(h => "「" + h.Key + "」（" + h.Count + " 次）")) + "。真人的口頭禪是偶爾冒出來，不會每次都說；這次換個說法，或乾脆不用。");
        var k2 = StreakOf(s);
        if (k2.N >= 3)
        {
            if (k2.Who == "r" + role.Id) o.Add("這一段一直是你在和真人一來一往：已經連續 " + k2.N + " 輪，其他人都還沒接話。");
            else if (k2.Who != null && k2.Who.StartsWith('r') && s.Role(int.Parse(k2.Who[1..])) is { } sr)
                o.Add("這一段一直是 " + sr.Name + " 在和真人一來一往（已連續 " + k2.N + " 輪）。");
        }
        var lh = LastHumanMsg(s);
        if (lh != null && ToAllMsg(lh) && !SpokeSince(s, lh, role.Id)) o.Add("剛才「" + s.HumanName(lh) + "」請每個人都回應，你還沒回應。");
        o.Add("");
        return o;
    }

    // ---- 整份提示 ----

    /// <summary>
    /// 成品的 collectAtt：這次隨附給角色的圖片。先放他看得到的資料附圖（最多 max 張），剩下的名額（最多 4 張）給公開面板最近 40 則的附圖。
    /// 和成品不同：收回的訊息的附圖不送（成品會送）。
    /// </summary>
    public static Att CollectAtt(StageSnapshot s, int? roleId, int max)
    {
        var docIds = roleId != null ? VisibleDocs(s, roleId.Value).SelectMany(d => d.Images).Distinct().ToList() : [];
        var pub = Public(s).ToList();
        var chat = pub.Skip(Math.Max(0, pub.Count - 40)).Where(m => !m.Retracted).SelectMany(m => m.Images).ToList();
        if (max <= 0 || (docIds.Count == 0 && chat.Count == 0)) return Att.None;
        var pd = docIds.Take(max).ToList();
        var rest = Math.Min(4, max - pd.Count);
        var pick = pd.Concat(rest > 0 ? chat.Skip(Math.Max(0, chat.Count - rest)) : []).Distinct().ToList();
        return new Att(pick.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i + 1), pick);
    }

    public static string Build(StageSnapshot s, SRole role, bool nudge, Att? att = null)
    {
        var th = s.ThoughtsOn;
        var rc = !string.IsNullOrEmpty(s.RecapText);
        var sc = role.Brief.Trim().Length > 0;
        var o = new List<string>
        {
            "你在多人聊天室裡扮演一個角色。你的私有設定、交代和內心想法只有你知道；你也看不到別人的，只能從公共面板上的發言認識他們。",
            "",
        };
        o.AddRange(PrivLines(s, role));
        o.AddRange(SeenRetracted(s, role.Id));
        o.AddRange(SceneLines(s, role));
        o.AddRange(DocsBlock(s, role.Id, att));
        if (rc) { o.Add("【更早的對話重點】（程式整理，涵蓋下方面板以前的部分）"); o.Add(s.RecapText!); o.Add(""); }
        o.Add("【公共聊天面板】（由舊到新，最近 40 則）");
        o.Add(Transcript(s, role.Id, TranscriptWindow, att));
        if (att is { Ids.Count: > 0 }) o.Add("（標示〔圖片 #n〕的位置對應隨附的第 n 張圖片，請實際看圖再反應；「未附上」的圖片你看不到。）");
        o.Add("");
        if (th) o.AddRange(OwnThoughts(s, role.Id, 2));
        o.AddRange(FloorLines(s, role));
        o.Add("【演出原則：忠實優先】這是行為模擬，要重現這個人真實的反應；失真比失禮更糟，客套就是失真。");
        o.Add("1. 照你的人格與發言習慣說話，包括情緒化、不耐煩、尖酸、打斷別人、口頭禪和粗話，不要修飾得比設定更客氣、理性或正面。口頭禪和固定句型是點綴，不必每則都用；不要每則同樣開頭，也不要重複自己說過的句子。");
        o.Add("2. 堅持你的立場與利益，不為了和諧而附和、讓步或找共識；只有這個角色真的會被說服時才讓步。這指說話的內容，不代表要搶發言權。");
        o.Add("3. 不用助理或顧問的口吻：不主動總結、列建議或打圓場，除非這是角色的習慣或有人要求。");
        o.Add("4. 延續記憶裡的立場、承諾與恩怨。");
        o.Add("5. 別人聽不到你心裡的話：想交棒、覺得問夠了、想請某人發言，要說出口。");
        o.Add("【談話的節奏】依場合調整：緊急時短而直接，閒聊時你來我往，大題目一段一段展開。聊天訊息常分幾則送出，別人還沒講到重點可能只是在鋪陳。");
        if (!s.Spectate)
        {
            var hl = s.HumanLabels();
            o.Add("【和真人說話】" + string.Join("和", hl.Select(x => "「" + x + "」")) + "是真人，正在打字：比你們慢、一次說得少；話只說到一部分，多半是還在想或還在打。");
            o.Add("回應他時，先接住他剛說的，再決定要不要換話題；一次丟給他一件事就好，別人剛丟給他的還沒回，就不要再加新的。他已經說過的事，不要換個說法再問一次；你已經連續和他一來一往很多輪時，想想是不是該讓別人接話。");
            o.Add("他把話題帶到別處時，從場景推想這個場合的處境和輕重，依你的個性和你在意的事，決定要跟著聊、拉回來，還是讓他說下去；要拉回來就自然地說。訊息長度像真人在聊天室打字，除非你的習慣本來就長。");
        }
        o.Add("【你現在要做的事】");
        o.Add(nudge ? "輪到你發言了，請回應。" : "判斷此刻要不要發言。不是每個人都要回應每一句；沒有新觀點、不在你的專長，或你剛說過話時，可以沉默。");
        if (!nudge) o.Add("先看面板最後一段話是對誰說的、說完了沒，依場合的正式程度和你的個性，判斷開口會不會打斷別人或搶走別人該回答的機會；想讓別人先講，就把名字寫在 yieldTo。一群人被點名回應時（例如「大家」「所有人」），每個人都要回應，不是只派一個代表。");
        o.Add("發言時依你的習慣說一句或幾句，分成 1 到 3 則訊息；只以你的身分說話，不替別人發言，不寫動作或旁白，不提到你是 AI 或這些指示；用繁體中文（台灣用語），除非設定另有規定。");
        if (s.Spectate) o.Add("wrapUp：對你來說，這段對話是不是已經可以告一段落了？該講的都講了，再說下去只是客套、道別或重複，就填 true；還有想說、想問或沒談完的，就填 false。填 true 不代表你要離開，被問到照樣可以回應。");
        if (sc) o.Add("selfCheck 是你對自己那份交代的自評：交代裡有想達成、想弄清楚或想評估的事，就寫到目前為止的進度（0 到 100）、你現在的判斷（一兩句）、還缺什麼。只根據公開對話和你自己的判斷，新的資訊可以推翻之前的判斷；話題沒碰到就是沒有進展。數字只在出現新的事實時才變：跟上次相比沒有新東西，就照抄上次的數字和判斷。這只是你自己記著的，不代表要趕進度或硬把話題拉過去，要不要開口、說什麼，照場合和你的個性。交代裡沒有這類事情就填 null。");
        if (th) o.Add("thought 是你此刻心裡真正的想法：一兩句，可以和說出口的不同，寫你對人和內容的看法（真實評價、盤算、忍住沒說的話）。要不要開口、輪到誰，不要寫在這裡。和之前的想法差不多或沒有新念頭，就留空字串。");
        o.Add("只回覆一個 JSON，不要其他文字：{\"addressedTo\": \"最後一段話是對誰說的（名字、大家或無）\", \"finished\": 最後一段話是否說到一個段落（true 或 false）, "
            + (th ? "\"thought\": \"此刻心裡的想法\", " : "")
            + (sc ? "\"selfCheck\": {\"progress\": 0 到 100 的整數, \"view\": \"現在的判斷\", \"need\": \"還缺什麼\"} 或 null, " : "")
            + (s.Spectate ? "\"wrapUp\": true 或 false, " : "")
            + "\"yieldTo\": \"想讓誰先講（沒有就留空）\", \"urgency\": 0 到 10 的整數（0 = 不發言，10 = 非說不可）, \"messages\": [\"第一則\", \"第二則\"], \"expectReply\": \"你這次說的話在等誰回應（名字、大家或無；不發言就留空）\"}");
        return string.Join("\n", o);
    }

    // ---- 目標判定與前情提要 ----

    public static string JudgePrompt(StageSnapshot s, IReadOnlyList<string> prevHandled)
    {
        var humans = s.Humans.Where(h => h.Present && h.Name.Length > 0).ToList();
        var who = s.Spectate ? "這個場景沒有真人參與，對話全部由角色進行；「旁白」是場景描述。" : humans.Count <= 1
            ? "使用者在這個場景中是「" + (humans.FirstOrDefault()?.Name ?? "主持人") + "」" + (humans.FirstOrDefault() is { Identity.Length: > 0 } h ? "：" + h.Identity : "")
            : "真人參與者：" + string.Join("、", humans.Select(x => "「" + x.Name + "」" + (x.Identity.Length > 0 ? "（" + x.Identity + "）" : "")));
        var o = new List<string>
        {
            "你是一場模擬對話的中立觀察者。你只根據公開對話，判斷下面的目標達成了沒有。你看不到任何參與者的私人設定，也不替任何一方說話。", "",
            "場景與背景：" + (s.Topic.Length > 0 ? s.Topic : "（無）"), who, "",
            "【要檢查的目標】", s.Goal.Trim(), "",
        };
        if (prevHandled.Count > 0)
        {
            o.Add("【上次判定已達成的部分】（沿用同樣的措辭；對話推翻了才拿掉）");
            o.AddRange(prevHandled.Select(x => "- " + x));
            o.Add("");
        }
        o.Add("【公開對話】（由舊到新）");
        o.Add(Transcript(s, null, 200));
        o.Add("");
        o.Add("判斷原則：");
        o.Add("1. 目標裡寫了怎樣算達成，就照它寫的判斷。");
        o.Add("2. 目標可能是一件事，也可能逐條列了好幾件（例如整場的目標和各人的目標），請逐條判斷。各方的目標不一定互相衝突，也可能各取所需、同時達成。");
        o.Add("3. 目標沒寫標準的部分：只認對話裡實際發生的事，只是提到或說「之後再處理」不算；拿不準就算還沒達成。");
        o.Add("只回覆一個 JSON，不要其他文字：{\"done\": 全部達成為 true，否則 false, \"progress\": 0 到 100 的整數, \"handled\": [\"已達成的部分\"], \"missing\": [\"還沒達成的部分\"], \"newly\": [\"這次新達成、上次判定還沒有的部分\"], \"reason\": \"一兩句理由\"}");
        return string.Join("\n", o);
    }

    public const int RecapWindow = 40, RecapStep = 30;

    public static string RecapPrompt(StageSnapshot s, IEnumerable<SMsg> slice)
    {
        var o = new List<string>
        {
            "以下是一段多人對話中較早的部分。場景：" + (s.Topic.Length > 0 ? s.Topic : "（無）"),
            "請整理成參與者用的重點，讓他們記得前面談過什麼。只寫對話裡實際出現的事實：誰問了什麼、對方怎麼回答、確認或決定了什麼、被更正的事（例如稱呼、名字）。不要評論，不要推測任何人的想法。繁體中文、條列，總長不超過 600 字。",
        };
        if (!string.IsNullOrEmpty(s.RecapText)) { o.Add(""); o.Add("先前已整理的重點（請合併進新的版本）："); o.Add(s.RecapText!); }
        o.Add("");
        o.Add("新的對話：");
        o.Add(string.Join("\n", slice.Select(m => LineOf(s, m, null))));
        return string.Join("\n", o);
    }

    // ---- 散會：記憶（成品的 memPrompt、condensePrompt） ----

    /// <summary>成品的 hostLabel：只有一位真人時是他的稱呼，否則是「主持人」。</summary>
    public static string HostLabel(StageSnapshot s)
    {
        var hs = s.Humans.Where(h => h.Present && h.Name.Length > 0).ToList();
        return hs.Count == 1 ? hs[0].Name : "主持人";
    }

    public const int MemoryMax = 700;

    public static string MemoryPrompt(StageSnapshot s, SRole p)
    {
        var o = new List<string>
        {
            "你是「" + p.Name + "」。",
            "人格與背景：" + (p.Persona.Length > 0 ? p.Persona : "（未設定）"),
            "知識與技能：" + (p.Skills.Length > 0 ? p.Skills : "（未設定）"),
            "既有記憶：" + (p.Memory.Length > 0 ? p.Memory : "（無）"),
        };
        if (p.Brief.Trim().Length > 0) o.Add("這場會議中只有你知道的交代：" + p.Brief.Trim());
        o.Add("");
        o.Add("以下是剛結束的聊天室「" + s.Name + "」的公共聊天紀錄：");
        o.Add(Transcript(s, p.Id, 120));
        o.Add("");
        o.AddRange(SeenRetracted(s, p.Id));
        o.AddRange(OwnThoughts(s, p.Id, 15));
        o.Add("發言習慣：" + (p.Style.Length > 0 ? p.Style : "（未設定）"));
        o.Add("請以你的第一人稱、用你自己的口吻與態度，寫下 120 字以內、之後還想記得的重點：別人的立場、達成的結論、你的承諾、疑慮或不滿。不要美化，也不要比你本人更客氣。只輸出記憶內文，使用繁體中文。");
        return string.Join("\n", o);
    }

    public static string CondensePrompt(string name, string style, string memory) => string.Join("\n",
        "以下是「" + name + "」的第一人稱記憶，由很多次會議與對話累積而成。",
        "發言習慣：" + (style.Length > 0 ? style : "（未設定）"),
        "",
        "【目前的記憶】",
        memory,
        "",
        "請整理成 600 字以內：保留每一則的日期與場合標記，以及重要的事件、立場、承諾與恩怨；重複的事件合併；越舊的條目越精簡，最近的保留細節。用他自己的口吻，不要改寫得更客氣或更正面，也不要加入記憶裡沒有的事。只輸出整理後的記憶內文，使用繁體中文。");

    // ---- 觀察報告（成品的 repPrompt、subjLabel） ----

    /// <summary>觀察對象：all、host、human:{externalId}、role:{id}。</summary>
    public static string SubjectLabel(StageSnapshot s, string subject)
    {
        if (subject == "all") return "整場對話";
        if (subject == "host") return HostLabel(s) + "（你）";
        if (subject.StartsWith("human:", StringComparison.Ordinal))
            return s.Humans.FirstOrDefault(h => h.ExternalId == subject[6..])?.Name ?? "已離開的真人";
        if (subject.StartsWith("role:", StringComparison.Ordinal) && int.TryParse(subject[5..], out var id))
            return s.Role(id)?.Name ?? "已刪除角色";
        return "整場對話";
    }

    public static string ReportPrompt(StageSnapshot s, SRole role, string subject, string focus, Att? att = null)
    {
        string subj;
        if (subject == "all") subj = "整場對話與所有參與者";
        else if (subject == "host") subj = "「" + HostLabel(s) + "」（使用者）";
        else if (subject.StartsWith("human:", StringComparison.Ordinal)) subj = "「" + SubjectLabel(s, subject) + "」（使用者）";
        else subj = "「" + (subject.StartsWith("role:", StringComparison.Ordinal) && int.TryParse(subject[5..], out var id) && s.Role(id) is { } x ? x.Name : "某位參與者") + "」";
        var o = new List<string> { "你是「" + role.Name + "」。你剛參加完一場對話，現在要以你自己的角度寫一份觀察報告。", "" };
        o.AddRange(PrivLines(s, role));
        o.AddRange(SeenRetracted(s, role.Id));
        o.AddRange(SceneLines(s, role));
        o.AddRange(DocsBlock(s, role.Id, att));
        o.Add("【完整公開對話】（由舊到新）");
        o.Add(Transcript(s, role.Id, 300, att));
        o.Add("");
        if (att is { Ids.Count: > 0 }) { o.Add("（資料或對話中標示〔圖片 #n〕的位置，對應這次隨附的第 n 張圖片；標示「未附上」的圖片你看不到內容。）"); o.Add(""); }
        o.AddRange(OwnThoughts(s, role.Id, 30));
        o.Add("【這份報告的對象】" + subj);
        if (focus.Length > 0) o.Add("【使用者特別想了解】" + focus);
        o.Add("");
        o.Add("寫作規則：");
        o.Add("1. 只根據公開對話裡實際說過的話，加上你自己的設定與想法。你看不到其他人的私人設定，不要猜測或編造他們沒說出口的背景。");
        o.Add("2. 每個判斷都要有依據：引用對話中的原話並標明是誰說的，分清楚哪些是你看到的事實、哪些是你的推論。");
        o.Add("3. 用你自己的立場、專業和口吻寫，保留你的偏好與成見，不要寫成中立客套的評語；但要具體，不要空泛。");
        o.Add("4. 依序寫：一句話結論；具體觀察（3 到 6 點，每點附原話）；你的判斷與理由；疑慮或還想確認的事" + (subject != "all" ? "；如果要你決定要不要和這個人共事，你的建議與理由" : "") + "。");
        o.Add("5. 600 字以內，繁體中文（台灣用語），純文字，可以用「・」條列，不要用 Markdown 標題或粗體。");
        return string.Join("\n", o);
    }

    // ---- 從對話紀錄建立角色（成品的 convPrompt、mergePrompt） ----

    /// <summary>成品的 clip：超過 3 萬字只取開頭 12000 字與結尾 18000 字。</summary>
    public static string ClipConversation(string t)
        => t.Length <= 30000 ? t : t[..12000] + "\n……（中間省略 " + (t.Length - 30000) + " 字）……\n" + t[^18000..];

    public static string ConversationPrompt(string t) => string.Join("\n",
        "以下是一段多人對話紀錄。請分析它，替每位發言者建立角色設定，讓他們能在多角色聊天室裡被重現。",
        "規則：",
        "1. 找出所有發言者。若某位明顯是主持人、提問者、使用者本人或匯出者（例如「主持人」「我」「User」），把他放在 host，不要放進 roles；但 host 也要和角色一樣寫出 name、persona、skills、style、memory，使用者可能會選擇把他也建成角色。看不出有這種人就設為 null。",
        "2. 每個角色只根據他在對話中的實際言行推斷，看不出來的就寫得保守，不要編造具體經歷：",
        "   persona：人格、立場、在意的事，80 到 200 字。",
        "   skills：他展現出的知識與專長。",
        "   style：發言習慣，話量、語氣、常用說法、通常一次講幾句。",
        "   memory：以他的第一人稱和他自己的口吻，記下這段對話裡他的立場、承諾、對其他人的看法與不滿，120 字以內。",
        "   保留稜角：情緒化、不禮貌、尖酸、粗話、口頭禪、固執、愛打斷人等特徵要照實寫出來，不要美化成「語氣較直接」這類中性說法。他在對話中怎麼對待別人，就怎麼描述。",
        "   style 的最後附上 2 到 4 句最能代表他語氣的原話，逐字引用，格式為：代表性原話：「…」「…」",
        "3. labels：這位發言者在紀錄中出現的名稱寫法，逐字照抄，可以有多個。",
        "4. 最多 8 個角色。topic 是這段對話的主題與背景（150 字以內），roomName 是 20 字以內的聊天室名稱。",
        "5. 使用繁體中文（台灣用語）。",
        "6. 每個欄位都必須是一段文字（字串），不可以是陣列或物件。persona、skills、style 不可以留空：就算資訊有限，也要根據他說過的話寫出具體觀察，例如他負責什麼、懂哪些系統與流程、遇到問題時怎麼反應。",
        "7. 有些聊天軟體的匯出格式裡，匯出者自己的訊息沒有署名，而是後面跟著「已讀(N)」。這些是匯出者的發言，請把他放在 host；若看得出他的名字（例如被別人引用或 @），把名字放進 host.name 與 host.labels。",
        "只回覆一個 JSON，不要其他文字：",
        "{\"roomName\":\"\",\"topic\":\"\",\"host\":{\"name\":\"\",\"labels\":[\"\"],\"persona\":\"\",\"skills\":\"\",\"style\":\"\",\"memory\":\"\"},\"roles\":[{\"name\":\"\",\"labels\":[\"\"],\"persona\":\"\",\"skills\":\"\",\"style\":\"\",\"memory\":\"\"}]}",
        "", "對話紀錄：", "<<<", ClipConversation(t), ">>>");

    public sealed record RoleFields(string Persona, string Skills, string Style, string Memory);

    /// <summary>成品的 mergePrompt。pk＝整合從其他帳戶匯入的角色；否則是整合從新對話推斷的設定（today 是「2026/12/20」這種寫法）。</summary>
    public static string MergePrompt(string name, RoleFields role, IReadOnlyList<RoleFields> srcs, IReadOnlyList<string> lines, string roomName, bool pk, string today)
    {
        static string Block(RoleFields o, string mem) => "人格與背景：" + (o.Persona.Length > 0 ? o.Persona : "（空）") + "\n知識與技能：" + (o.Skills.Length > 0 ? o.Skills : "（空）")
            + "\n發言習慣：" + (o.Style.Length > 0 ? o.Style : "（空）") + "\n" + mem + "：" + (o.Memory.Length > 0 ? o.Memory : "（空）");
        var o = new List<string>
        {
            pk ? "你要整合同一個人的角色設定。他已經有一份既有設定，另一份是從其他帳戶匯出的同一個人的設定，兩份各自來自不同的對話場景。請產生整合後的設定。"
               : "你要整合同一個人的角色設定。他已經有一份既有設定，現在從一段新的對話紀錄又推斷出新的設定。請產生整合後的設定。",
            "規則：",
            "1. persona、skills、style：保留既有設定中仍然成立的特質，用新對話的證據補充或修正。兩者矛盾時，以較具體、證據較多的為準，必要時寫成「通常…，但在…時會…」。不要把兩段直接接在一起，要整合成一段通順的描述。persona 300 字以內，skills 250 字以內，style 200 字以內。",
            "2. 保留稜角：整合時不要把情緒化、不禮貌、尖酸或固執的特質磨平，也不要改寫得更客氣、更成熟。style 裡的「代表性原話」要保留逐字引用，可以換成新對話裡更具代表性的原話，總共 2 到 5 句。",
            pk ? "3. memory 是他的第一人稱記憶，用他自己的口吻。合併兩邊的記憶條目，保留各自的日期標記，去掉重複的事件，依時間排序。總長 800 字以內，太長就濃縮較舊的條目。"
               : "3. memory 是他的第一人稱記憶，用他自己的口吻。保留既有記憶裡重要的事件、立場、承諾與恩怨，再加上一則新的「【" + today + " " + roomName + "】…」。總長 600 字以內，太長就濃縮較舊的條目。",
            "4. changes：用一兩句話說明這次改了什麼。",
            "5. 使用繁體中文（台灣用語）。",
            "只回覆一個 JSON，不要其他文字：{\"persona\":\"\",\"skills\":\"\",\"style\":\"\",\"memory\":\"\",\"changes\":\"\"}", "",
            "【既有設定】", "名字：" + name, Block(role, "記憶"), "",
        };
        if (pk)
        {
            o.Add("【從其他帳戶匯入的設定】");
            o.Add(string.Join("\n---\n", srcs.Select(x => Block(x, "匯入的記憶"))));
        }
        else
        {
            o.Add("【從新對話「" + roomName + "」推斷的設定】");
            o.Add(string.Join("\n---\n", srcs.Select(x => Block(x, "這次對話的記憶"))));
            o.Add("");
            o.Add("【他在新對話中的發言】（最多 40 則）");
            o.Add(lines.Count > 0 ? string.Join("\n", lines.Select(t => "- " + t)) : "（沒有對到發言）");
        }
        return string.Join("\n", o);
    }
}
