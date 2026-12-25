namespace RoleStage.Server.Platforms;

/// <summary>平台的性質：通訊（私訊、群組）或社群（發文、留言）。介面依性質顯示不同的分頁。</summary>
public enum PlatformKind { Messaging, Social }

/// <summary>
/// 一個外部平台。Key 是擴充功能與 API 用的代號（RelayConversation.Platform）。
/// Available：已經有擴充功能的轉接程式可以用；其他是規劃中，只在平台總覽顯示。
/// </summary>
public sealed record PlatformInfo(string Key, string Name, PlatformKind Kind, bool Available, string Summary, IReadOnlyList<string> Actions, string? Needs = null)
{
    public string KindName => Kind == PlatformKind.Messaging ? "通訊" : "社群";
    /// <summary>社群平台的網址（帳號頁、貼文）。</summary>
    public string WebBase => Key switch { "threads" => "https://www.threads.com", "x" => "https://x.com", _ => "" };
    public string ProfileUrl(string handle) => WebBase + (Key == "x" ? "/" + handle : "/@" + handle);
    public string PostUrl(string handle, string code) => WebBase + (Key == "x" ? "/" + handle + "/status/" + code : "/@" + handle + "/post/" + code);
    /// <summary>一篇最多幾個字：Threads 500；X 以中文計約 140（中文一個字算兩個字元，上限 280）。</summary>
    public int PostLimit => Key == "x" ? 140 : 500;

    /// <summary>平台專屬的管理頁：Team+ 是代答頁，社群平台是 /platforms/{代號}。</summary>
    public string? Page => Key == "teamplus" ? "/relay" : Available && Kind == PlatformKind.Social ? "/platforms/" + Key : null;
}

/// <summary>
/// 平台登記表。角色庫、學習建議、送出紀錄是各平台共用的；每個平台各自有讀寫畫面的轉接程式（擴充功能）與管理頁。
/// </summary>
public static class PlatformCatalog
{
    public static readonly IReadOnlyList<PlatformInfo> All =
    [
        new("teamplus", "Team+", PlatformKind.Messaging, true, "公司通訊軟體的網頁版：讀私訊與群組、依規則代答、學習", ["讀訊息", "回覆訊息（草稿或自動）", "相片", "學習"]),
        new("threads", "Threads", PlatformKind.Social, true, "存下你瀏覽時看到的貼文、追蹤帳號、趨勢分析、預演角色會怎麼發文與回覆、從貼文學習",
            ["讀貼文、個人頁與動態", "追蹤帳號", "趨勢分析", "預演發文與回覆", "學習"]),
        new("x", "X", PlatformKind.Social, true, "存下你瀏覽時看到的貼文、追蹤帳號、趨勢分析、預演與排程發文、從貼文學習",
            ["讀時間軸、貼文與個人頁", "追蹤帳號", "趨勢分析", "預演與排程發文", "學習"]),
        new("telegram", "Telegram", PlatformKind.Messaging, false, "網頁版的私訊與群組代答", ["讀訊息", "回覆訊息", "相片"], "需要網頁版（/k/ 或 /a/）的畫面結構"),
    ];

    public static PlatformInfo? Get(string? key) => All.FirstOrDefault(p => p.Key == (key ?? "").Trim().ToLowerInvariant());

    /// <summary>顯示用的名稱；不認得的代號照原樣。</summary>
    public static string NameOf(string? key) => Get(key)?.Name ?? (key ?? "");
}
