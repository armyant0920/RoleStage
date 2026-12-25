namespace RoleStage.Data.Entities;

/// <summary>管理員帳號。</summary>
public class AdminUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";
    /// <summary>大寫的帳號，用來不分大小寫比對。</summary>
    public string NormalizedUserName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }
    /// <summary>連續登入失敗的次數（成功後歸零）。</summary>
    public int FailedLogins { get; set; }
    /// <summary>鎖到這個時間之前不能登入（連續失敗太多次）。</summary>
    public DateTime? LockedUntil { get; set; }
    /// <summary>兩步驟驗證的金鑰（Base32，以 Data Protection 加密）。設定中還沒確認時 TotpEnabled 是 false。</summary>
    public string? TotpSecret { get; set; }
    public bool TotpEnabled { get; set; }
    /// <summary>最後一次用過的驗證碼時間格（同一組驗證碼不能用兩次）。</summary>
    public long TotpLastStep { get; set; }
    /// <summary>備用碼的雜湊（一行一個，用過就刪掉）。</summary>
    public string RecoveryCodes { get; set; } = "";
    /// <summary>登入的版本：改密碼、改兩步驟驗證、按「登出所有裝置」時加一，舊的登入就失效。</summary>
    public int SessionVersion { get; set; }
}

/// <summary>安全紀錄：登入成功與失敗、鎖定、兩步驟驗證的變更、被擋下的連線來源等。保留最近 1000 筆。</summary>
public class SecurityEvent
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    /// <summary>login、login-failed、locked、2fa-failed、2fa-on、2fa-off、recovery-used、logout-all、blocked、approve-denied、password。</summary>
    public string Kind { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Detail { get; set; } = "";
}

public enum AiProviderKind
{
    /// <summary>OpenAI 相容的 chat/completions（Ollama、vLLM、內部模型等）。</summary>
    OpenAiCompatible = 0,
    /// <summary>Anthropic Messages API。</summary>
    Anthropic = 1,
    /// <summary>以子行程呼叫這台電腦上已登入的 Claude Code。</summary>
    ClaudeCode = 2,
}

/// <summary>AI 來源。</summary>
public class AiProvider
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public AiProviderKind Kind { get; set; }
    /// <summary>API 位址（OpenAI 相容、Anthropic）或執行檔路徑（Claude Code）。</summary>
    public string? Endpoint { get; set; }
    /// <summary>以 Data Protection 加密的金鑰。</summary>
    public string? ProtectedApiKey { get; set; }
    public string? ApiKeyHint { get; set; }
    public string? ModelQuick { get; set; }
    public string ModelDefault { get; set; } = "";
    public string? ModelComplex { get; set; }
    public int MaxConcurrency { get; set; } = 3;
    /// <summary>可以送圖片給模型（OpenAI 相容與 Anthropic；Claude Code 不送）。</summary>
    public bool SupportsImages { get; set; }
    /// <summary>每次呼叫的逾時秒數。</summary>
    public int TimeoutSeconds { get; set; } = 180;
    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>呼叫 RoleStage API 的系統（例如 ChatNow）。</summary>
public class ApiClient
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>金鑰的 SHA-256（十六進位）。金鑰本身只在建立時顯示一次。</summary>
    public string KeyHash { get; set; } = "";
    public string KeyHint { get; set; } = "";
    /// <summary>可以讀寫主持人的私密內容（私下交代、資料、內心獨白、自評、送出紀錄）。ChatNow 不需要。</summary>
    public bool HostAccess { get; set; }
    /// <summary>不能用這把金鑰核准送出（草稿要在 RoleStage 的管理頁登入後核准）。</summary>
    public bool NoApprove { get; set; }
    public bool IsDisabled { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    /// <summary>這個用戶端是 ChatNow 時，RoleStage 呼叫 ChatNow API 的網址（由 ChatNow 透過 PUT /api/chatnow/connection 告知）。</summary>
    public string? ChatNowUrl { get; set; }
}

/// <summary>角色在某個 ChatNow 站台（用戶端）的機器人帳號。權杖與 Webhook 密鑰加密存放。</summary>
public class ChatNowBot
{
    public int Id { get; set; }
    public int ClientId { get; set; }
    public int RoleId { get; set; }
    /// <summary>ChatNow 那邊機器人的使用者編號。</summary>
    public int BotUserId { get; set; }
    /// <summary>機器人的 API 權杖（cnb_…），以 Data Protection 加密。</summary>
    public string Token { get; set; } = "";
    /// <summary>Webhook 密鑰（whsec_…），以 Data Protection 加密。</summary>
    public string WebhookSecret { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>角色發言的節奏。Fast 是原本的速度（多則之間稍微停頓）；Human 依字數模擬打字；Instant 不等。</summary>
public enum StagePacing { Fast = 0, Human = 1, Instant = 2 }

/// <summary>場次接到哪個外部聊天平台（通道）。</summary>
/// <summary>場次接到哪個外部平台。Relay 是「代答」：瀏覽器擴充功能讀使用者自己帳號收到的訊息，代替他回覆（目前是 Team+）。</summary>
public enum StageChannel { None = 0, ChatNow = 1, Relay = 2 }

/// <summary>
/// 要送到外部平台的發言狀態。Draft：代答的草稿，等使用者決定；Approved：草稿已核准，等擴充功能送出。
/// </summary>
public enum OutboundState { None = 0, Pending = 1, Sent = 2, Failed = 3, Draft = 4, Approved = 5 }

/// <summary>代答對話的處理方式（介面上的說明見 RoleStage.Server 的 RelayModes）。</summary>
public enum RelayMode
{
    /// <summary>不代答：只存列表上那一行預覽，不打開、不存訊息、不回覆。</summary>
    Record = 0,
    /// <summary>寫草稿，等使用者按送出。</summary>
    Draft = 1,
    /// <summary>自動送出（送出前等幾秒，可以取消）。</summary>
    Auto = 2,
    /// <summary>只讀不回：打開並存下完整訊息（學習的材料），從不回覆。</summary>
    ReadOnly = 3,
    /// <summary>忽略：連預覽都不存，只留對話名稱。</summary>
    Ignore = 4,
}

/// <summary>代答的整體設定（每個用戶端金鑰一份，也就是每個使用者的擴充功能）。</summary>
public class RelayProfile
{
    public int ClientId { get; set; }
    /// <summary>平台上的自己（擴充功能從頁面讀到的顯示名稱），用來判斷「@我」。</summary>
    public string MeName { get; set; } = "";
    /// <summary>代表自己回覆的角色（分身）。</summary>
    public int? RoleId { get; set; }
    /// <summary>自動送出前等幾秒（這段時間可以在面板取消）。</summary>
    public int AutoDelaySeconds { get; set; } = 10;
    /// <summary>每小時最多自動送出幾則；超過的改成草稿。</summary>
    public int HourlyCap { get; set; } = 20;
    /// <summary>暫停代答：不產生回覆，已排的自動回覆改成草稿。</summary>
    public bool Paused { get; set; }
    public DateTime? LastSeenAt { get; set; }
    /// <summary>擴充功能回報的狀態（版本、是否允許切換對話）。</summary>
    public string? AgentInfo { get; set; }
    /// <summary>不在背景準備學習建議（預設會準備，但都要使用者確認才寫入角色）。</summary>
    public bool LearnOff { get; set; }
}

public enum RelaySuggestionStatus { New = 0, Done = 1, Dismissed = 2 }

/// <summary>
/// 背景準備好的學習建議：從代答存下的新訊息（不含分身代答的話）整理成對話紀錄並分析好，
/// 使用者在「匯入對話」的確認畫面逐一決定整合、新建或略過，確認後才寫入角色。
/// </summary>
public class RelaySuggestion
{
    public int Id { get; set; }
    public int ClientId { get; set; }
    /// <summary>整理好的對話紀錄（分析的輸入）。</summary>
    public string Text { get; set; } = "";
    /// <summary>AI 的分析結果（JSON）。</summary>
    public string Raw { get; set; } = "";
    /// <summary>給人看的摘要：哪些對話、幾則、分析出哪些人。</summary>
    public string Summary { get; set; } = "";
    public RelaySuggestionStatus Status { get; set; }
    public long? LogId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DoneAt { get; set; }
}

/// <summary>代答的一個對話（個人或群組）。訊息存在對應的場次。</summary>
public class RelayConversation
{
    public int Id { get; set; }
    public int ClientId { get; set; }
    /// <summary>平台（teamplus）。</summary>
    public string Platform { get; set; } = "";
    /// <summary>平台上的對話代號（Team+ 的 data-key）。</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsGroup { get; set; }
    /// <summary>存訊息的場次（第一次讀到訊息時才建立）。</summary>
    public int? StageId { get; set; }
    public RelayMode Mode { get; set; }
    /// <summary>含這些字（逗號或換行分隔，任一個）才回；空白表示不限。</summary>
    public string Include { get; set; } = "";
    /// <summary>含這些字就不回。</summary>
    public string Exclude { get; set; } = "";
    /// <summary>群組裡只在被 @ 時回。</summary>
    public bool MentionOnly { get; set; }
    /// <summary>回覆時段（格式同角色的回覆時段）；空白表示不限。</summary>
    public string ReplyHours { get; set; } = "";
    /// <summary>這個對話用的分身（空白用整體設定）。</summary>
    public int? RoleId { get; set; }
    /// <summary>不放進學習建議：背景學習略過這個對話（訊息仍存在這個對話自己的紀錄；「自己選對話學習」時仍可選）。</summary>
    public bool NoMemory { get; set; }
    /// <summary>背景學習已經整理到這一場的第幾則（之後的才是新的）。</summary>
    public int LearnedSeq { get; set; }
    /// <summary>
    /// 使用者給對話的標籤（一行一個）。只用來在「代答」頁分類、篩選；和角色的標籤分開，不佔角色標籤的數量。
    /// </summary>
    public string Tags { get; set; } = "";
    /// <summary>在 Team+ 對話列表上的位置（0 在最上面；Team+ 依最近的訊息排序，釘選的在前）。</summary>
    public int ListOrder { get; set; }

    public const int MaxTags = TagText.MaxTags;
    public const int MaxTagLength = TagText.MaxLength;

    public IEnumerable<string> TagList() => TagText.List(Tags);

    public static string NormalizeTags(IEnumerable<string> tags) => TagText.Normalize(tags);
    /// <summary>列表上看到的最後一則（平台截短過）與時間、未讀數。</summary>
    public string Preview { get; set; } = "";
    public string PreviewTime { get; set; } = "";
    public int Unread { get; set; }
    /// <summary>上次讀完整個對話時的列表內容；和現在不同就要再讀。</summary>
    public string ReadMark { get; set; } = "";
    /// <summary>第一次讀完整個對話的時間；之前的訊息只當背景，不回覆。</summary>
    public DateTime? FirstReadAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>角色庫中的角色。</summary>
public class Role
{
    public int Id { get; set; }
    /// <summary>角色包中的 id，匯入匯出時用來對應同一個角色。</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string NormalizedName { get; set; } = "";
    public string Color { get; set; } = "#1673c9";
    /// <summary>quick、default 或 complex。</summary>
    public string Tier { get; set; } = "default";
    /// <summary>別名，以換行分隔。</summary>
    public string Aliases { get; set; } = "";
    public string Persona { get; set; } = "";
    public string Skills { get; set; } = "";
    public string Memory { get; set; } = "";
    public string Style { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public IEnumerable<string> AliasList()
        => Aliases.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>貼在這個角色身上的標籤。</summary>
    public List<RoleTag> Tags { get; set; } = [];
    /// <summary>每次發言最多拆成幾則訊息（1–5）；0 表示預設 3 則（和成品相同）。</summary>
    public int MaxMessages { get; set; }

    /// <summary>
    /// 回覆時段（只用在接到聊天群組的場次），例如「一至五 09:00-18:00」；空白表示隨時都會回。
    /// 時段外角色顯示離線、不回話。格式見 RoleStage.Server 的 ReplyHours。
    /// </summary>
    public string ReplyHours { get; set; } = "";

    /// <summary>
    /// 自動累積記憶（只用在接到聊天群組的場次）：對話安靜下來後，角色自己把新的對話寫進記憶，
    /// 用的是散會寫記憶的同一套提示。寫入前自動存一版。
    /// </summary>
    public bool AutoMemory { get; set; }
}

/// <summary>
/// 角色的標籤，用來分類與篩選角色庫（比照 ChatNow 的標籤：名稱不分大小寫不重複、顏色用名稱、一個角色可以有多個）。
/// 只是管理用的分類，不會出現在任何提示裡，也不給用戶端。
/// </summary>
public class Tag
{
    public const int MaxNameLength = 20;
    /// <summary>最多可以建立的標籤數。</summary>
    public const int MaxCount = 50;
    /// <summary>可選的顏色（和 ChatNow 相同）；實際色碼由畫面決定。</summary>
    public static readonly IReadOnlyList<string> Colors = ["blue", "green", "orange", "purple", "red", "teal", "pink", "yellow", "gray"];

    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>不分大小寫比對名稱是否重複時使用。</summary>
    public string NormalizedName { get; set; } = "";
    public string Color { get; set; } = "gray";
    public DateTime CreatedAt { get; set; }
    public List<RoleTag> Roles { get; set; } = [];

    public static string Normalize(string name) => name.Trim().ToUpperInvariant();
}

/// <summary>貼在某個角色身上的標籤。</summary>
/// <summary>
/// 角色在某個平台上的習慣（例如在通訊軟體說話正式、在社群隨性、很少留言只按讚）。
/// 人格、知識、記憶是各平台共用的；這裡補上該平台特有的說話與互動方式，角色在那個平台發言時加進發言習慣。
/// </summary>
public class RolePlatformHabit
{
    public const int MaxLength = 2000;

    public int Id { get; set; }
    public int RoleId { get; set; }
    /// <summary>平台代號（teamplus、threads…，見 RoleStage.Server 的 PlatformCatalog）。</summary>
    public string Platform { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public class RoleTag
{
    public int TagId { get; set; }
    public int RoleId { get; set; }
}

public enum StageStatus { Open = 0, Ended = 1 }

/// <summary>一場對話（成品中的「聊天室」）。</summary>
public class Stage
{
    public int Id { get; set; }
    /// <summary>建立的用戶端；管理頁建立的是 null。</summary>
    public int? ClientId { get; set; }
    /// <summary>用戶端那邊的編號（例如 ChatNow 的對話編號），同一個用戶端內唯一。</summary>
    public string? ExternalRef { get; set; }
    public string Name { get; set; } = "";
    /// <summary>使用者給場次的標籤（一行一個，見 <see cref="TagText"/>）。只用來在「場次」頁分類、篩選；和角色的標籤分開。</summary>
    public string Tags { get; set; } = "";
    /// <summary>
    /// 從另一台 RoleStage 的備份匯入的場次：「來源識別碼:原本的編號」。之後再匯入同一台的備份時，對到這一場就更新它（單向同步），不另建一份。
    /// </summary>
    public string? ImportRef { get; set; }
    /// <summary>匯入時那一場內容的雜湊；再次匯入時一樣就不動。</summary>
    public string? ImportHash { get; set; }
    public string Topic { get; set; } = "";
    public StageStatus Status { get; set; }
    public int MaxTurns { get; set; } = 8;
    public int QuietSeconds { get; set; } = 4;
    public bool ThoughtsOn { get; set; } = true;
    public bool ThinkLite { get; set; }
    /// <summary>主持方旁觀（不在場）：角色之間自己對話，提示不列真人。</summary>
    public bool Spectate { get; set; }
    /// <summary>封存：不在清單上列出（成品的 archived）。</summary>
    public bool Archived { get; set; }
    public string Goal { get; set; } = "";
    public bool GoalAuto { get; set; }
    /// <summary>上次目標判定的結果（JSON）。</summary>
    public string? GoalState { get; set; }
    public string? RecapText { get; set; }
    /// <summary>前情提要涵蓋到第幾則公開訊息（不含）。</summary>
    public int RecapUpto { get; set; }
    public int LimitMinutes { get; set; }
    public DateTime? StartedAt { get; set; }
    public int? AiProviderId { get; set; }
    /// <summary>主持人在用戶端的編號（例如 ChatNow 使用者編號）。</summary>
    public string? HostExternalId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>角色發言的節奏。</summary>
    public StagePacing Pacing { get; set; }
    /// <summary>綁定的外部平台。</summary>
    public StageChannel Channel { get; set; }
    /// <summary>外部平台的對話編號（ChatNow 的群組編號）。</summary>
    public long? ChannelConversationId { get; set; }
    /// <summary>已處理到的外部訊息編號（重新啟動後從這裡補齊）。</summary>
    public long ChannelCursor { get; set; }

    public List<StageRole> Roles { get; set; } = [];
    public List<StageHuman> Humans { get; set; } = [];
    public List<StageDocument> Documents { get; set; } = [];
}

public class StageRole
{
    public int Id { get; set; }
    public int StageId { get; set; }
    public int RoleId { get; set; }
    public Role Role { get; set; } = null!;
    /// <summary>私下交代，只有這個角色看得到。</summary>
    public string Brief { get; set; } = "";
    public bool Muted { get; set; }
    public int Position { get; set; }
    public DateTime JoinedAt { get; set; }
    /// <summary>觀察員「只影響下一次發言」的耳語，以換行分隔；角色發言後清掉。</summary>
    public string Whispers { get; set; } = "";
    /// <summary>這個角色在這場的記憶寫到哪一則（訊息的 Seq）；自動累積記憶只寫之後的對話。</summary>
    public int MemorySeq { get; set; }
}

public enum InviteKind
{
    /// <summary>以真人身分加入，只看得到公開內容。</summary>
    Participant = 0,
    /// <summary>觀察員：代表一個角色，看得到他的設定、交代、資料與內心獨白，可以對他耳語。</summary>
    Observer = 1,
}

/// <summary>邀請連結（成品受試模式的受試者與觀察員）。連結本身只存雜湊，可以撤銷。</summary>
public class StageInvite
{
    public long Id { get; set; }
    public int StageId { get; set; }
    public InviteKind Kind { get; set; }
    /// <summary>觀察員代表的角色。</summary>
    public int? RoleId { get; set; }
    /// <summary>受邀者的稱呼（加入時可以改）。</summary>
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? JoinedAt { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public DateTime? RevokedAt { get; set; }

    /// <summary>以真人身分加入時，在場次裡的真人編號。</summary>
    public string HumanExternalId => "inv" + Id;
}

/// <summary>觀察員對角色的耳語（只有那個角色、他的觀察員與主持人知道）。</summary>
public class StageWhisper
{
    public long Id { get; set; }
    public int StageId { get; set; }
    public int RoleId { get; set; }
    public long? InviteId { get; set; }
    public string Text { get; set; } = "";
    /// <summary>true：只影響下一次發言；false：寫進私下交代，之後都記得。</summary>
    public bool Once { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class StageHuman
{
    public int Id { get; set; }
    public int StageId { get; set; }
    /// <summary>用戶端那邊的使用者編號。</summary>
    public string ExternalId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>他在這個場景中的身分（所有角色都看得到）。</summary>
    public string Identity { get; set; } = "";
    /// <summary>還在場（例如還是群組成員）。</summary>
    public bool Present { get; set; } = true;
    public DateTime CreatedAt { get; set; }
}

public class StageDocument
{
    public int Id { get; set; }
    public int StageId { get; set; }
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>所有角色都看得到。false 時只有 <see cref="VisibleRoleIds"/> 的角色看得到。</summary>
    public bool VisibleToAll { get; set; } = true;
    /// <summary>看得到的角色編號，以逗號分隔。</summary>
    public string VisibleRoleIds { get; set; } = "";
    public int Position { get; set; }
    /// <summary>附圖（StageImage 的編號，逗號分隔，最多 4 張）。</summary>
    public string ImageIds { get; set; } = "";

    public IEnumerable<int> VisibleRoleIdList()
        => VisibleRoleIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var v) ? v : 0).Where(x => x > 0);
}

public enum MessageKind
{
    Human = 0,
    Role = 1,
    /// <summary>旁白：公開，不屬於任何人。</summary>
    Narration = 2,
    /// <summary>系統訊息。HostOnly 時只有主持人看得到。</summary>
    System = 3,
}

public class StageMessage
{
    public long Id { get; set; }
    public int StageId { get; set; }
    /// <summary>這場中的順序（從 1 開始）。</summary>
    public int Seq { get; set; }
    public MessageKind Kind { get; set; }
    public int? HumanId { get; set; }
    public int? RoleId { get; set; }
    /// <summary>發言時的名稱。</summary>
    public string SpeakerName { get; set; } = "";
    public string Text { get; set; } = "";
    public bool HostOnly { get; set; }
    /// <summary>主持人代替角色發言（只有主持人知道）。</summary>
    public bool Puppet { get; set; }
    /// <summary>用戶端那邊的訊息編號，用來去重與收回。</summary>
    public string? ExternalId { get; set; }
    /// <summary>場次接到外部平台時，這則發言要不要、有沒有送出去。</summary>
    public OutboundState OutboundState { get; set; }
    /// <summary>送出失敗的原因（給主持人看）。</summary>
    public string? OutboundError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RetractedAt { get; set; }
    /// <summary>收回前已經被問過的角色編號（逗號分隔）：他們記得原文。</summary>
    public string? RetractSeenBy { get; set; }
    public Guid? RoundId { get; set; }
    /// <summary>附圖（StageImage 的編號，逗號分隔）。</summary>
    public string? ImageIds { get; set; }
}

/// <summary>
/// 訊息或資料的附圖（瀏覽器先縮成 JPEG）。上傳後還沒用在任何場次時 StageId 是 null，一段時間後清掉。
/// 刪除場次時一起刪除。
/// </summary>
public class StageImage
{
    public long Id { get; set; }
    public int? StageId { get; set; }
    public string MediaType { get; set; } = "image/jpeg";
    public byte[] Data { get; set; } = [];
    public DateTime CreatedAt { get; set; }
}

public static class ImageIdList
{
    public static long[] Parse(string? s) => (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => long.TryParse(x, out var v) ? v : 0).Where(x => x > 0).ToArray();
    public static string Join(IEnumerable<long> ids) => string.Join(",", ids.Distinct());
}

public class Thought
{
    public long Id { get; set; }
    public int StageId { get; set; }
    public int RoleId { get; set; }
    public string Text { get; set; } = "";
    public long? AfterMessageId { get; set; }
    public Guid? RoundId { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class SelfCheck
{
    public long Id { get; set; }
    public int StageId { get; set; }
    public int RoleId { get; set; }
    public int Progress { get; set; }
    public string View { get; set; } = "";
    public string Need { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public enum PromptPurpose { Role = 0, Judge = 1, Recap = 2, Test = 3, Memory = 4, Condense = 5, Report = 6, Analyze = 7, Merge = 8, Trend = 9, Rehearse = 10 }

/// <summary>角色的舊版本（成品的 role.history）：手動編輯、寫入記憶、匯入覆蓋、還原前自動保存，每個角色最多 10 版。</summary>
public class RoleVersion
{
    public long Id { get; set; }
    public int RoleId { get; set; }
    /// <summary>為什麼存這一版，例如「手動編輯前」「散會寫入記憶前（週會）」。</summary>
    public string Reason { get; set; } = "";
    public string Persona { get; set; } = "";
    public string Skills { get; set; } = "";
    public string Style { get; set; } = "";
    public string Memory { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>觀察報告：與會角色依公開對話與自己的設定寫的報告。每場最多保留 30 份。</summary>
public class StageReport
{
    public long Id { get; set; }
    public int StageId { get; set; }
    public int RoleId { get; set; }
    /// <summary>寫報告時的角色名稱。</summary>
    public string RoleName { get; set; } = "";
    /// <summary>觀察對象：all、host、human:{externalId} 或 role:{id}。</summary>
    public string Subject { get; set; } = "";
    /// <summary>觀察對象的顯示名稱。</summary>
    public string SubjectLabel { get; set; } = "";
    public string Focus { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>送出紀錄：每次呼叫 AI 的完整提示與原始回覆。</summary>
public class PromptLog
{
    public long Id { get; set; }
    public int? StageId { get; set; }
    public int? RoleId { get; set; }
    public PromptPurpose Purpose { get; set; }
    public Guid? RoundId { get; set; }
    public string Prompt { get; set; } = "";
    public string? Response { get; set; }
    /// <summary>洩漏檢查找到的項目，以換行分隔；空字串表示沒有。</summary>
    public string Leaks { get; set; } = "";
    public string? Error { get; set; }
    public int? ProviderId { get; set; }
    public string? Model { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int DurationMs { get; set; }
    /// <summary>角色回覆的摘要：意願、是否發言。</summary>
    public string? Summary { get; set; }
    /// <summary>這次隨附送出的圖片編號（逗號分隔）。</summary>
    public string? ImageIds { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 存成文字欄位的簡單標籤（一行一個）：代答的對話與場次用來分類、篩選。
/// 和角色的標籤（<see cref="Tag"/>，有顏色、總數上限、和 ChatNow 對齊）分開，不佔角色標籤的數量。
/// </summary>
public static class TagText
{
    public const int MaxTags = 10;
    public const int MaxLength = 20;

    public static IEnumerable<string> List(string? tags) => (tags ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>整理標籤：去空白、去重複（不分大小寫）、限制長度與數量。</summary>
    public static string Normalize(IEnumerable<string> tags)
        => string.Join("\n", tags.Select(t => t.Trim()).Where(t => t.Length > 0).Select(t => t.Length > MaxLength ? t[..MaxLength] : t)
            .DistinctBy(t => t.ToLowerInvariant()).Take(MaxTags));

    public static string Add(string? tags, string tag) => Normalize(List(tags).Append(tag));

    public static string Remove(string? tags, string tag) => Normalize(List(tags).Where(t => !t.Equals(tag.Trim(), StringComparison.OrdinalIgnoreCase)));
}

/// <summary>這一台 RoleStage 的設定值（鍵值）。例如 InstanceId：這個資料庫的識別碼，備份時寫進檔案，讓另一台可以單向同步。</summary>
public class AppSetting
{
    public const string InstanceId = "InstanceId";

    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>
/// 社群平台（Threads 等）上看過的帳號。擴充功能讀到貼文、個人頁時記下來；使用者可以把它設成「追蹤」（趨勢與學習的對象）、
/// 標成「我」（自己的帳號），或對應到角色庫裡的角色（從它的貼文學習時整合進那個角色）。
/// </summary>
public class SocialAccount
{
    public int Id { get; set; }
    /// <summary>擴充功能的用戶端（每個使用者一份資料）。</summary>
    public int ClientId { get; set; }
    /// <summary>平台代號（threads…）。</summary>
    public string Platform { get; set; } = "";
    /// <summary>帳號（不含 @）。</summary>
    public string Handle { get; set; } = "";
    /// <summary>小寫的帳號，不分大小寫比對用。</summary>
    public string HandleNorm { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Bio { get; set; } = "";
    /// <summary>個人頁上顯示的粉絲數（照畫面上的文字，例如「1.2 萬位粉絲」）。</summary>
    public string Followers { get; set; } = "";
    public bool Tracked { get; set; }
    public bool IsMe { get; set; }
    /// <summary>這個帳號的貼文不存圖片（平台設定為要存時，可以個別關掉）。</summary>
    public bool NoMedia { get; set; }
    public int? RoleId { get; set; }
    /// <summary>標籤（一行一個，見 TagText）。</summary>
    public string Tags { get; set; } = "";
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    /// <summary>上次讀到個人頁的時間。</summary>
    public DateTime? ProfileAt { get; set; }
    /// <summary>大頭貼（擴充功能縮成小張 JPEG）。</summary>
    public byte[]? AvatarData { get; set; }
    public string? AvatarType { get; set; }
    public DateTime? AvatarAt { get; set; }

    public static string Norm(string? handle) => (handle ?? "").Trim().TrimStart('@').ToLowerInvariant();
}

/// <summary>社群平台上看過的一篇貼文或留言（以平台上的貼文代號辨認同一篇）。</summary>
public class SocialPost
{
    public const int MaxText = 4000;

    public long Id { get; set; }
    public int ClientId { get; set; }
    public string Platform { get; set; } = "";
    /// <summary>平台上的貼文代號（Threads 網址 /@帳號/post/代號 的代號）。</summary>
    public string Code { get; set; } = "";
    public string AuthorHandle { get; set; } = "";
    public string AuthorNorm { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime? PostedAt { get; set; }
    /// <summary>在哪一篇串文底下（留言時是那篇串文的代號；本身是串文時是 null）。</summary>
    public string? ThreadCode { get; set; }
    /// <summary>引用的另一篇貼文的代號。</summary>
    public string? QuoteCode { get; set; }
    /// <summary>畫面上的讚、回覆、轉發數（照畫面上的文字）。</summary>
    public string Stats { get; set; } = "";
    /// <summary>附的相片與影片數。</summary>
    public int Media { get; set; }
    /// <summary>從哪一種畫面讀到的：feed、post、profile、activity。</summary>
    public string Source { get; set; } = "";
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
}

public enum SocialMediaKind { Image = 0, Video = 1 }

/// <summary>
/// 社群貼文的圖片（擴充功能下載、縮成 JPEG）與影片：影片不存本體，只存封面（有的話）與影片的網址。
/// 以貼文代號與第幾張辨認；貼文被刪掉時一起刪。
/// </summary>
public class SocialMedia
{
    public long Id { get; set; }
    public int ClientId { get; set; }
    public string Platform { get; set; } = "";
    public string PostCode { get; set; } = "";
    /// <summary>這篇的第幾個（從 0 開始）。</summary>
    public int Index { get; set; }
    public SocialMediaKind Kind { get; set; }
    public string MediaType { get; set; } = "image/jpeg";
    /// <summary>圖片（影片時是封面）；沒有時是 null。</summary>
    public byte[]? Data { get; set; }
    public int Bytes { get; set; }
    /// <summary>影片的網址（平台上的網址可能過一段時間就失效，貼文本身的網址不會）。</summary>
    public string? VideoUrl { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>社群平台的動態（通知）：誰回覆、提及、追蹤了你等。</summary>
public class SocialNotice
{
    public long Id { get; set; }
    public int ClientId { get; set; }
    public string Platform { get; set; } = "";
    /// <summary>辨認同一則的雜湊。</summary>
    public string Key { get; set; } = "";
    public string ActorHandle { get; set; } = "";
    /// <summary>畫面上的文字（一行一段，例如「回覆了你的串文」與回覆的內容）。</summary>
    public string Text { get; set; } = "";
    /// <summary>相關的貼文代號（回覆、提及的那一篇）。</summary>
    public string? PostCode { get; set; }
    /// <summary>動態頁上的分段標題（例如「今天」「最近 7 天」）。</summary>
    public string Section { get; set; } = "";
    public DateTime? At { get; set; }
    public DateTime SeenAt { get; set; }
}

/// <summary>趨勢分析的結果：AI 讀追蹤帳號最近的貼文整理出的話題、語氣與可以切入的點。</summary>
public class SocialTrend
{
    public long Id { get; set; }
    public int ClientId { get; set; }
    public string Platform { get; set; } = "";
    /// <summary>分析了什麼（例如「追蹤的 5 個帳號，最近 7 天 120 篇」）。</summary>
    public string Scope { get; set; } = "";
    public string Text { get; set; } = "";
    public long? LogId { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Preview：預演（只看，不送出）；Draft：草稿，等你核准；Approved：已核准，SendAfter 之後由擴充功能送出；
/// Sent：已送出；Failed：送出失敗（Error 是原因）；Rejected：不要了。
/// </summary>
public enum SocialDraftStatus { Preview = 0, Draft = 1, Approved = 2, Sent = 3, Failed = 4, Rejected = 5 }

/// <summary>角色在社群平台上寫的一篇貼文或回覆：預演、草稿、排定送出、已送出。</summary>
public class SocialDraft
{
    public long Id { get; set; }
    public int ClientId { get; set; }
    public string Platform { get; set; } = "";
    public int RoleId { get; set; }
    /// <summary>回覆哪一篇（null 表示是發文）。</summary>
    public string? ReplyToCode { get; set; }
    public string Text { get; set; } = "";
    /// <summary>根據什麼寫的（主題、趨勢、要回覆的貼文）。</summary>
    public string Basis { get; set; } = "";
    public SocialDraftStatus Status { get; set; }
    public long? LogId { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>怎麼來的：預演、排程、手動（顯示用）。</summary>
    public string Note { get; set; } = "";
    /// <summary>核准後，這個時間之後才送（這段時間可以取消）。</summary>
    public DateTime? SendAfter { get; set; }
    /// <summary>擴充功能開始送的時間（避免兩個分頁同時送同一篇）。</summary>
    public DateTime? ClaimedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public string? Error { get; set; }
    /// <summary>送出後在平台上的貼文代號（之後讀到自己的貼文時對上）。這些貼文是 AI 寫的，不拿來學、不當成角色自己的語氣範本。</summary>
    public string? PostedCode { get; set; }
}

/// <summary>
/// 社群平台的排程發文（每個用戶端、每個平台一份）：每隔一段時間，在允許的時段內由角色寫一篇貼文。
/// 預設寫成草稿等你核准；開了自動送出才排定送出（送出前等一段時間，可以取消）。
/// </summary>
public class SocialSchedule
{
    public int Id { get; set; }
    public int ClientId { get; set; }
    public string Platform { get; set; } = "";
    public bool Enabled { get; set; }
    /// <summary>用哪個角色寫（null：你的帳號對應的角色）。</summary>
    public int? RoleId { get; set; }
    /// <summary>每隔幾分鐘寫一篇。</summary>
    public int IntervalMinutes { get; set; } = 240;
    /// <summary>允許發文的時段（和角色的回覆時段同一種寫法，例如「09:00-22:00」，空白表示隨時）。</summary>
    public string Hours { get; set; } = "";
    /// <summary>發文的方向，一行一個，依序輪流（空白表示依趨勢與角色自己決定）。</summary>
    public string Topics { get; set; } = "";
    public int TopicIndex { get; set; }
    /// <summary>寫好直接排定送出（不勾：寫成草稿等你核准）。</summary>
    public bool AutoSend { get; set; }
    /// <summary>自動送出前等幾分鐘（這段時間可以取消）。</summary>
    public int AutoDelayMinutes { get; set; } = 10;
    /// <summary>24 小時內最多寫幾篇。</summary>
    public int DailyCap { get; set; } = 3;
    /// <summary>寫之前，趨勢分析超過一天就先更新。</summary>
    public bool RefreshTrend { get; set; } = true;
    public DateTime? NextAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    public string? LastError { get; set; }
}
