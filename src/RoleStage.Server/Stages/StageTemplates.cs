using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Stages;

public sealed record StageTemplate(string Key, string Label, string Name, string Topic, int MaxTurns, string HostName, string HostAs, string[] Docs, string Goal, int Limit);

/// <summary>場景範本與範例（成品的 TPL 與 loadDemo）。內容是虛構的。</summary>
public static class StageTemplates
{
    public static readonly StageTemplate[] All =
    [
        new("interview", "面試", "面試模擬",
            "（公司名稱）（職缺名稱）的面試。面試官會依職務需求和履歷提問，確認技術能力、解決問題的方式、團隊合作與動機；最後保留時間讓應徵者發問。",
            3, "應徵者", "應徵這個職缺的候選人，由使用者本人扮演", ["履歷", "職務需求"],
            "面試官已針對職務需求中的每一項核心能力提問並得到具體回答，也讓應徵者有機會發問。", 0),
        new("drill", "情境演練", "情境演練",
            "（描述這個職務曾經或未來會遇到的狀況，例如：上線前一天發現效能問題，相關單位要決定延期還是照原計畫上線。）",
            6, "負責人", "這個狀況的負責人，由使用者本人扮演，要提出處理方式並取得共識", ["狀況說明"],
            "得出明確的決議：要做什麼、誰負責、何時完成，並回應了主要的反對意見。", 0),
        new("meet", "認識新環境", "認識新同事",
            "新成員第一次和團隊見面，輕鬆聊聊各自的工作內容、合作方式與習慣，讓新成員提前認識大家。",
            4, "新同事", "剛加入團隊的新成員，由使用者本人扮演", [], "", 0),
        new("free", "自由討論", "新的討論", "", 8, "", "", [], "", 0),
    ];

    private sealed record DemoRole(string Name, int Color, string Persona, string Skills, string Style);

    private static readonly DemoRole[] Demo =
    [
        new("阿哲", 1, "效能工程師，十年後端調校經驗。相信「沒有量測就沒有優化」，對未經壓測就上線非常反感，也看不起為了新而新的技術。",
            "C#、SQL Server 執行計畫與索引、快取策略、壓力測試、APM 監控數據判讀。", "直接，常用數字說話，一次一到兩句。不同意時會直接講「這個我不同意」。"),
        new("美玲", 3, "維運與機房負責人，管預算與硬體。經歷過好幾次半夜當機，非常保守，最在意尖峰負載和成本。",
            "IIS、VM 資源配置、CPU 與記憶體容量規劃、監控告警、備援與還原演練、採購預算。", "話不多，只在資源、穩定度或成本有風險時開口，常反問「尖峰時會怎樣？」"),
        new("Kevin", 4, "架構師，熱愛新技術，一直想把舊 WebForm 拆成微服務，覺得不轉型就會被淘汰。",
            ".NET 8、ASP.NET Core Web API、Docker、訊息佇列、OpenAPI、API Gateway、雲端架構。", "健談、樂觀，常一次連講好幾則，喜歡畫大藍圖。"),
        new("雅婷", 0, "資安工程師，做過多次稽核與事件應變。認為對外開放的 API 預設就是被攻擊的目標。",
            "OWASP API Security Top 10、OAuth 2.0 與 API 金鑰管理、速率限制、日誌稽核、個資法。", "平常沉默，一旦看到安全風險會連發好幾則，語氣嚴肅但具體。"),
    ];

    /// <summary>載入範例：4 個虛構角色與一場「訂單查詢 API 改版」。同名的角色已經存在時沿用，不重複建立。</summary>
    public static async Task<Stage> LoadDemoAsync(RoleStageDb db, RoleLibrary lib, StageService stages, CancellationToken ct)
    {
        var ids = new List<int>();
        foreach (var d in Demo)
        {
            var norm = RoleLibrary.Normalize(d.Name);
            var r = await db.Roles.FirstOrDefaultAsync(x => x.NormalizedName == norm, ct);
            if (r == null)
            {
                r = new Role { Name = d.Name, Color = RoleLibrary.Colors[d.Color], Tier = "default", Persona = d.Persona, Skills = d.Skills, Style = d.Style };
                await lib.SaveAsync(r, ct);
            }
            ids.Add(r.Id);
        }
        var s = await stages.CreateAsync(null, "訂單查詢 API 改版",
            "舊的 WebForm 訂單查詢頁要改成 API，讓外部合作廠商串接。尖峰預估每秒 200 次查詢，資料表約 3000 萬筆。現有兩台 4 核 8GB 的 VM，今年預算不增加，三個月內要上線。",
            null, ids, ct);
        s.HostExternalId = StageService.HostHumanId;
        await stages.SaveAsync(s, ct);
        await stages.UpsertHumanAsync(s, new HumanInput(StageService.HostHumanId, "主持人"), ct);
        return s;
    }
}
