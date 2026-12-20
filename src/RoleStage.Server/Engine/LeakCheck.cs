namespace RoleStage.Server.Engine;

/// <summary>
/// 洩漏檢查（成品的 leakCheck）：在送出的提示裡找不該出現的別人的私密內容。
/// 新增私密資訊的種類時，要同時擴充這裡與隔離測試。
/// </summary>
public static class LeakCheck
{
    public static List<string> Find(string prompt, int selfId, StageSnapshot s, IReadOnlyCollection<long>? sentImages = null)
    {
        var hits = new List<string>();
        foreach (var x in s.Roles)
        {
            if (x.Id == selfId) continue;
            foreach (var (v, label) in new[] { (x.Persona, "人格與背景"), (x.Skills, "知識與技能"), (x.Memory, "記憶"), (x.Style, "發言習慣") })
            {
                var t = v.Trim();
                if (t.Length >= 6 && prompt.Contains(t, StringComparison.Ordinal)) hits.Add(x.Name + "的" + label);
            }
            var b = x.Brief.Trim();
            if (b.Length >= 6 && prompt.Contains(b, StringComparison.Ordinal)) hits.Add(x.Name + "的私下交代");
            if (x.Whispers.Any(w => w.Length >= 6 && prompt.Contains(w, StringComparison.Ordinal))) hits.Add(x.Name + "的耳語");
        }
        var pub = string.Join("\n", s.Messages.Select(m => m.Text));
        foreach (var c in s.SelfChecks)
        {
            if (c.RoleId == selfId) continue;
            if (c.View.Length >= 12 && prompt.Contains(c.View, StringComparison.Ordinal) && !pub.Contains(c.View, StringComparison.Ordinal))
                hits.Add((s.Role(c.RoleId)?.Name ?? "已移除的角色") + "的自評");
        }
        foreach (var t in s.Thoughts)
        {
            if (t.RoleId == selfId) continue;
            if (t.Text.Length >= 12 && prompt.Contains(t.Text, StringComparison.Ordinal) && !pub.Contains(t.Text, StringComparison.Ordinal))
                hits.Add((s.Role(t.RoleId)?.Name ?? "已移除的角色") + "的內心想法");
        }
        var mine = PromptBuilder.VisibleDocs(s, selfId).ToHashSet();
        foreach (var d in s.Docs)
        {
            var v = d.Text.Trim();
            if (v.Length >= 10 && !mine.Contains(d) && prompt.Contains(TextUtil.Clip(v, 300), StringComparison.Ordinal))
                hits.Add("沒給他看的資料《" + (d.Title.Length > 0 ? d.Title : "資料") + "》");
        }
        // 被收回的訊息：只有收回前被問過的角色可以看到原文
        foreach (var m in s.Messages)
        {
            if (!m.Retracted || m.RetractSeenBy.Contains(selfId)) continue;
            var v = m.Text.Trim();
            if (v.Length >= 12 && prompt.Contains(v, StringComparison.Ordinal)) hits.Add("收回前他沒看過的訊息");
        }
        // 隨附的圖片（成品的 imgLeaks）：只能是公開面板上（沒收回）的附圖，或他看得到的資料附圖
        if (sentImages is { Count: > 0 })
        {
            var ok = PromptBuilder.Public(s).Where(m => !m.Retracted).SelectMany(m => m.Images)
                .Concat(PromptBuilder.VisibleDocs(s, selfId).SelectMany(d => d.Images)).ToHashSet();
            if (sentImages.Any(x => !ok.Contains(x))) hits.Add("沒給他看的圖片");
        }
        return hits.Distinct().ToList();
    }
}
