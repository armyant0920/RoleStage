using System.ComponentModel.DataAnnotations;
using RoleStage.Data.Entities;
using RoleStage.Server.Engine;

namespace RoleStage.Server.Api;

public sealed record RoleSummaryDto(int Id, string Key, string Name, string[] Aliases, string Color);

public sealed class HumanDto
{
    /// <summary>用戶端那邊的使用者編號。</summary>
    [Required(ErrorMessage = "需要 externalId")]
    [StringLength(100)]
    public string ExternalId { get; set; } = "";
    [StringLength(64)]
    public string? Name { get; set; }
    /// <summary>這位真人在場景中的身分，所有角色都看得到。不傳則不變。</summary>
    [StringLength(300)]
    public string? Identity { get; set; }
    /// <summary>還在場。false 時角色不再把這位真人當成在場者。</summary>
    public bool? Present { get; set; }
}

public sealed class CreateStageRequest
{
    [StringLength(100)]
    public string? Name { get; set; }
    /// <summary>場景與背景，所有角色都看得到。</summary>
    public string? Topic { get; set; }
    /// <summary>用戶端那邊的編號（例如對話編號）。同一個用戶端內唯一。</summary>
    [StringLength(100)]
    public string? ExternalRef { get; set; }
    public List<int> RoleIds { get; set; } = [];
    public List<HumanDto> Humans { get; set; } = [];
    /// <summary>主持人在用戶端的使用者編號。</summary>
    [StringLength(100)]
    public string? HostExternalId { get; set; }
    [Range(1, 40)]
    public int? MaxTurns { get; set; }
    [Range(0, 60)]
    public int? QuietSeconds { get; set; }
    /// <summary>角色發言的節奏：Fast（預設，多則之間稍微停頓）、Human（依字數模擬打字）、Instant（不等）。</summary>
    public StagePacing? Pacing { get; set; }
}

public sealed class UpdateStageRequest
{
    [StringLength(100)]
    public string? Name { get; set; }
    public string? Topic { get; set; }
    [Range(1, 40)]
    public int? MaxTurns { get; set; }
    [Range(0, 60)]
    public int? QuietSeconds { get; set; }
    /// <summary>角色發言的節奏：Fast（預設，多則之間稍微停頓）、Human（依字數模擬打字）、Instant（不等）。</summary>
    public StagePacing? Pacing { get; set; }
    /// <summary>Open 或 Ended。</summary>
    public StageStatus? Status { get; set; }
    [StringLength(100)]
    public string? HostExternalId { get; set; }
}

public sealed record StageRoleDto(int Id, string Name, string Color, bool Muted);

public sealed record StageHumanDto(string ExternalId, string Name, string Identity, bool Present);

public sealed record StageActivityDto(bool Busy, bool Paused, bool WaitingHuman, int[] Thinking, bool Judging);

public sealed record StageDto(
    int Id, string Name, string Topic, StageStatus Status, string? ExternalRef, string? HostExternalId,
    int MaxTurns, int QuietSeconds, List<StageRoleDto> Roles, List<StageHumanDto> Humans, StageActivityDto Activity,
    DateTime CreatedAt, DateTime UpdatedAt);

public sealed class PostMessageRequest
{
    /// <summary>說話的真人。第一次出現時自動加入這場。</summary>
    [Required(ErrorMessage = "需要 human")]
    public HumanDto Human { get; set; } = new();
    [StringLength(4000)]
    public string Text { get; set; } = "";
    /// <summary>用戶端那邊的訊息編號：重複送出只記一次，收回時用它指定。</summary>
    [StringLength(100)]
    public string? ExternalId { get; set; }
    /// <summary>附圖：先用 POST /api/stages/{id}/images 上傳拿到的編號（最多 8 張）。有附圖時 text 可以是空的。</summary>
    public List<long>? ImageIds { get; set; }
}

public sealed record SpeakerDto(string Type, int? RoleId, string? HumanExternalId, string Name);

/// <summary>ImageIds：附圖編號，用 GET /api/stages/{id}/images/{imageId} 取得。</summary>
public sealed record MessageDto(int Seq, MessageKind Kind, SpeakerDto Speaker, string Text, bool Retracted, string? ExternalId, DateTime CreatedAt, long[] ImageIds);

public sealed class ImageUploadRequest
{
    /// <summary>data URL：data:image/jpeg;base64,…（JPEG、PNG、WebP、GIF，3 MB 以內；建議先縮到 1280 像素以內）。</summary>
    [Required(ErrorMessage = "需要 data")]
    public string Data { get; set; } = "";
}

public sealed record ImageDto(long Id);

public sealed record MessagesDto(List<MessageDto> Items, int Last, StageActivityDto Activity);

public sealed class AddRoleRequest
{
    [Required]
    public int RoleId { get; set; }
}

public sealed class HostLinkRequest
{
    /// <summary>主持人在用戶端的使用者編號；會記成這場的主持人。</summary>
    [StringLength(100)]
    public string? HostExternalId { get; set; }
}

public sealed record HostLinkDto(string Url, DateTime ExpiresAt);

// ---- 主持人專用 ----

public sealed class HostRoleRequest
{
    /// <summary>私下交代，只有這個角色看得到。</summary>
    [StringLength(3000)]
    public string? Brief { get; set; }
    public bool? Muted { get; set; }
}

public sealed class HostSettingsRequest
{
    [StringLength(100)]
    public string? Name { get; set; }
    /// <summary>場景與背景（所有角色都看得到）。</summary>
    public string? Topic { get; set; }
    [Range(1, 40)]
    public int? MaxTurns { get; set; }
    [Range(0, 60)]
    public int? QuietSeconds { get; set; }
    [StringLength(2000)]
    public string? Goal { get; set; }
    public bool? GoalAuto { get; set; }
    public bool? ThoughtsOn { get; set; }
    [Range(0, 240)]
    public int? LimitMinutes { get; set; }
    public int? AiProviderId { get; set; }
    /// <summary>清除 AI 來源設定，改用預設。</summary>
    public bool? UseDefaultProvider { get; set; }
}

public sealed class HostDocDto
{
    [StringLength(60)]
    public string Title { get; set; } = "";
    [StringLength(20000)]
    public string Text { get; set; } = "";
    /// <summary>所有角色都看得到；false 時只有 VisibleRoleIds。</summary>
    public bool VisibleToAll { get; set; } = true;
    public List<int> VisibleRoleIds { get; set; } = [];
    /// <summary>附圖（上傳後拿到的編號，最多 4 張）。</summary>
    public List<long> ImageIds { get; set; } = [];
}

public sealed class HostTextRequest
{
    [Required]
    [StringLength(4000)]
    public string Text { get; set; } = "";
    /// <summary>代替哪個角色發言（puppet 時必填）。</summary>
    public int? RoleId { get; set; }
}

public sealed class HostControlRequest
{
    /// <summary>pause、resume、nudge、checkGoal。</summary>
    [Required]
    public string Action { get; set; } = "";
    public int? RoleId { get; set; }
}

public sealed record HostMessageDto(int Seq, long Id, MessageKind Kind, SpeakerDto Speaker, string Text, bool HostOnly, bool Puppet, bool Retracted, DateTime CreatedAt, Guid? RoundId, long[] ImageIds);

public sealed record ThoughtDto(long Id, int RoleId, string Text, long? AfterMessageId, DateTime CreatedAt);

public sealed record SelfCheckDto(int RoleId, int Progress, string View, string Need, DateTime CreatedAt);

public sealed record HostStageRoleDto(int Id, string Name, string Color, bool Muted, string Brief);

public sealed record HostViewDto(
    StageDto Stage, string Goal, bool GoalAuto, bool ThoughtsOn, int LimitMinutes, DateTime? StartedAt, int? AiProviderId,
    GoalStateDto? GoalState, string? Recap, List<HostStageRoleDto> Roles, List<HostDocDto> Documents,
    List<HostMessageDto> Messages, List<ThoughtDto> Thoughts, List<SelfCheckDto> SelfChecks, string? LastError, bool Spectate, bool ThinkLite,
    // 接在哪個外部平台：None 或 ChatNow
    string Channel);

public sealed record RoundLogDto(long Id, int? RoleId, string? Summary, string Leaks, string? Error);

// ---- 散會與觀察報告 ----

public sealed class MemoryDraftRequest
{
    /// <summary>要寫記憶的角色；不傳就是這場的所有角色。</summary>
    public List<int>? RoleIds { get; set; }
}

public sealed class MemorySaveRequest
{
    /// <summary>每個角色要寫進記憶的內容（可以先用草稿再修改）。空的不寫。</summary>
    public List<MemoryItemDto> Items { get; set; } = [];
}

public sealed class MemoryItemDto
{
    public int RoleId { get; set; }
    [StringLength(400)]
    public string Text { get; set; } = "";
}

public sealed class ReportRequest
{
    /// <summary>誰來寫；不傳就是這場的所有角色。</summary>
    public List<int>? RoleIds { get; set; }
    /// <summary>觀察對象：all（整場）、host（唯一的真人）、human:{externalId}、role:{id}。</summary>
    [Required]
    public string Subject { get; set; } = "all";
    /// <summary>特別想了解的事（選填）。</summary>
    [StringLength(1000)]
    public string? Focus { get; set; }
}

public sealed record StageReportDto(long Id, int RoleId, string RoleName, string Subject, string SubjectLabel, string Focus, string Text, DateTime CreatedAt);

public sealed class CloneRequest
{
    /// <summary>新場次的名稱；不傳或和原本相同時是「原名（副本）」。</summary>
    [StringLength(100)]
    public string? Name { get; set; }
}

public sealed record CloneResultDto(int Id, string Name);

public sealed class PostGuestMessageRequest
{
    [StringLength(4000)]
    public string Text { get; set; } = "";
    [StringLength(100)]
    public string? ExternalId { get; set; }
    public List<long>? ImageIds { get; set; }
}

// ---- 邀請連結 ----

public sealed class InviteRequest
{
    /// <summary>Participant（以真人身分加入）或 Observer（代表一個角色的觀察員）。</summary>
    public InviteKind Kind { get; set; }
    /// <summary>觀察員代表的角色。</summary>
    public int? RoleId { get; set; }
    [StringLength(64)]
    public string? Name { get; set; }
}

public sealed record InviteDto(long Id, InviteKind Kind, int? RoleId, string Name, DateTime CreatedAt, DateTime? JoinedAt, DateTime? LastSeenAt, bool Revoked);

public sealed record InviteCreatedDto(InviteDto Invite, string Url);
