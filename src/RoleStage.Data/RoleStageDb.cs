using Microsoft.EntityFrameworkCore;
using RoleStage.Data.Entities;

namespace RoleStage.Data;

public class RoleStageDb(DbContextOptions<RoleStageDb> options) : DbContext(options)
{
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<SecurityEvent> SecurityEvents => Set<SecurityEvent>();
    public DbSet<AiProvider> AiProviders => Set<AiProvider>();
    public DbSet<ApiClient> ApiClients => Set<ApiClient>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<ChatNowBot> ChatNowBots => Set<ChatNowBot>();
    public DbSet<RoleTag> RoleTags => Set<RoleTag>();
    public DbSet<Stage> Stages => Set<Stage>();
    public DbSet<RoleVersion> RoleVersions => Set<RoleVersion>();
    public DbSet<StageReport> StageReports => Set<StageReport>();
    public DbSet<StageImage> StageImages => Set<StageImage>();
    public DbSet<StageInvite> StageInvites => Set<StageInvite>();
    public DbSet<StageWhisper> StageWhispers => Set<StageWhisper>();
    public DbSet<StageRole> StageRoles => Set<StageRole>();
    public DbSet<StageHuman> StageHumans => Set<StageHuman>();
    public DbSet<StageDocument> StageDocuments => Set<StageDocument>();
    public DbSet<StageMessage> StageMessages => Set<StageMessage>();
    public DbSet<Thought> Thoughts => Set<Thought>();
    public DbSet<SelfCheck> SelfChecks => Set<SelfCheck>();
    public DbSet<RelayProfile> RelayProfiles => Set<RelayProfile>();
    public DbSet<RelayConversation> RelayConversations => Set<RelayConversation>();
    public DbSet<RelaySuggestion> RelaySuggestions => Set<RelaySuggestion>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<RolePlatformHabit> RolePlatformHabits => Set<RolePlatformHabit>();
    public DbSet<SocialAccount> SocialAccounts => Set<SocialAccount>();
    public DbSet<SocialPost> SocialPosts => Set<SocialPost>();
    public DbSet<SocialNotice> SocialNotices => Set<SocialNotice>();
    public DbSet<SocialTrend> SocialTrends => Set<SocialTrend>();
    public DbSet<SocialDraft> SocialDrafts => Set<SocialDraft>();
    public DbSet<SocialSchedule> SocialSchedules => Set<SocialSchedule>();
    public DbSet<SocialMedia> SocialMedia => Set<SocialMedia>();
    public DbSet<PromptLog> PromptLogs => Set<PromptLog>();

    /// <summary>時間一律存 UTC；從資料庫讀回時標成 UTC，序列化時才會帶 Z。</summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        b.Properties<DateTime>().HaveConversion<UtcConverter>();
        b.Properties<DateTime?>().HaveConversion<UtcConverter>();
    }

    private sealed class UtcConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AdminUser>(e =>
        {
            e.Property(x => x.UserName).HasMaxLength(64);
            e.Property(x => x.NormalizedUserName).HasMaxLength(64);
            e.HasIndex(x => x.NormalizedUserName).IsUnique();
            e.Property(x => x.PasswordHash).HasMaxLength(200);
            e.Property(x => x.TotpSecret).HasMaxLength(1000);
            e.Property(x => x.RecoveryCodes).HasMaxLength(1000);
        });
        b.Entity<AiProvider>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.Endpoint).HasMaxLength(500);
            e.Property(x => x.ProtectedApiKey).HasMaxLength(2000);
            e.Property(x => x.ApiKeyHint).HasMaxLength(16);
            e.Property(x => x.ModelQuick).HasMaxLength(200);
            e.Property(x => x.ModelDefault).HasMaxLength(200);
            e.Property(x => x.ModelComplex).HasMaxLength(200);
        });
        b.Entity<SecurityEvent>(e =>
        {
            e.HasIndex(x => x.At);
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.UserName).HasMaxLength(64);
            e.Property(x => x.Ip).HasMaxLength(64);
            e.Property(x => x.Detail).HasMaxLength(300);
        });
        b.Entity<ApiClient>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.KeyHash).HasMaxLength(64);
            e.HasIndex(x => x.KeyHash).IsUnique();
            e.Property(x => x.KeyHint).HasMaxLength(16);
            e.Property(x => x.ChatNowUrl).HasMaxLength(300);
        });
        b.Entity<RelayProfile>(e =>
        {
            e.HasKey(x => x.ClientId);
            e.Property(x => x.MeName).HasMaxLength(100);
            e.Property(x => x.AgentInfo).HasMaxLength(300);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AppSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(64);
            e.Property(x => x.Value).HasMaxLength(400);
        });
        b.Entity<RelaySuggestion>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Status });
            e.Property(x => x.Summary).HasMaxLength(500);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RelayConversation>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform, x.Key }).IsUnique();
            e.HasIndex(x => x.StageId).IsUnique();
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Include).HasMaxLength(500);
            e.Property(x => x.Tags).HasMaxLength(300);
            e.Property(x => x.Exclude).HasMaxLength(500);
            e.Property(x => x.ReplyHours).HasMaxLength(300);
            e.Property(x => x.Preview).HasMaxLength(300);
            e.Property(x => x.PreviewTime).HasMaxLength(40);
            e.Property(x => x.ReadMark).HasMaxLength(400);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ChatNowBot>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.RoleId }).IsUnique();
            e.HasIndex(x => new { x.ClientId, x.BotUserId }).IsUnique();
            e.Property(x => x.Token).HasMaxLength(1000);
            e.Property(x => x.WebhookSecret).HasMaxLength(1000);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Role>(e =>
        {
            e.Property(x => x.Key).HasMaxLength(64);
            e.HasIndex(x => x.Key).IsUnique();
            e.Property(x => x.Name).HasMaxLength(40);
            e.Property(x => x.NormalizedName).HasMaxLength(40);
            e.HasIndex(x => x.NormalizedName);
            e.Property(x => x.Color).HasMaxLength(16);
            e.Property(x => x.Tier).HasMaxLength(16);
            e.Property(x => x.Aliases).HasMaxLength(500);
            e.Property(x => x.ReplyHours).HasMaxLength(300);
            e.HasMany(x => x.Tags).WithOne().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Tag>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(Tag.MaxNameLength);
            e.Property(x => x.NormalizedName).HasMaxLength(Tag.MaxNameLength);
            e.HasIndex(x => x.NormalizedName).IsUnique();
            e.Property(x => x.Color).HasMaxLength(16).IsUnicode(false);
            e.HasMany(x => x.Roles).WithOne().HasForeignKey(x => x.TagId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RolePlatformHabit>(e =>
        {
            e.HasIndex(x => new { x.RoleId, x.Platform }).IsUnique();
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.Text).HasMaxLength(RolePlatformHabit.MaxLength);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SocialAccount>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform, x.HandleNorm }).IsUnique();
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.Handle).HasMaxLength(64);
            e.Property(x => x.HandleNorm).HasMaxLength(64);
            e.Property(x => x.DisplayName).HasMaxLength(100);
            e.Property(x => x.Bio).HasMaxLength(1000);
            e.Property(x => x.Followers).HasMaxLength(40);
            e.Property(x => x.AvatarType).HasMaxLength(40);
            e.Property(x => x.Tags).HasMaxLength(300);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<SocialPost>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform, x.Code }).IsUnique();
            e.HasIndex(x => new { x.ClientId, x.Platform, x.AuthorNorm, x.PostedAt });
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.Code).HasMaxLength(64);
            e.Property(x => x.AuthorHandle).HasMaxLength(64);
            e.Property(x => x.AuthorNorm).HasMaxLength(64);
            e.Property(x => x.Text).HasMaxLength(SocialPost.MaxText);
            e.Property(x => x.ThreadCode).HasMaxLength(64);
            e.Property(x => x.QuoteCode).HasMaxLength(64);
            e.Property(x => x.Stats).HasMaxLength(100);
            e.Property(x => x.Source).HasMaxLength(16);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SocialNotice>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform, x.Key }).IsUnique();
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.Key).HasMaxLength(64);
            e.Property(x => x.ActorHandle).HasMaxLength(64);
            e.Property(x => x.Text).HasMaxLength(1000);
            e.Property(x => x.PostCode).HasMaxLength(64);
            e.Property(x => x.Section).HasMaxLength(40);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SocialTrend>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform, x.CreatedAt });
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.Scope).HasMaxLength(300);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SocialDraft>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform, x.Status });
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.ReplyToCode).HasMaxLength(64);
            e.Property(x => x.Text).HasMaxLength(4000);
            e.Property(x => x.Basis).HasMaxLength(1000);
            e.Property(x => x.Note).HasMaxLength(40);
            e.Property(x => x.Error).HasMaxLength(500);
            e.Property(x => x.PostedCode).HasMaxLength(64);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SocialMedia>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform, x.PostCode, x.Index }).IsUnique();
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.PostCode).HasMaxLength(64);
            e.Property(x => x.MediaType).HasMaxLength(40);
            e.Property(x => x.VideoUrl).HasMaxLength(2000);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SocialSchedule>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.Platform }).IsUnique();
            e.Property(x => x.Platform).HasMaxLength(16);
            e.Property(x => x.Hours).HasMaxLength(300);
            e.Property(x => x.Topics).HasMaxLength(2000);
            e.Property(x => x.LastError).HasMaxLength(500);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<RoleTag>(e =>
        {
            e.HasKey(x => new { x.TagId, x.RoleId });
            e.HasIndex(x => x.RoleId);
        });
        b.Entity<Stage>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.ExternalRef).HasMaxLength(100);
            e.Property(x => x.Tags).HasMaxLength(300);
            e.Property(x => x.ImportRef).HasMaxLength(120);
            e.Property(x => x.ImportHash).HasMaxLength(64);
            e.HasIndex(x => x.ImportRef);
            e.Property(x => x.HostExternalId).HasMaxLength(100);
            e.HasIndex(x => new { x.ClientId, x.ExternalRef }).IsUnique(); // SQL Server 會自動加上 IS NOT NULL 篩選：沒有 ExternalRef 的場次不受限制
            e.HasMany(x => x.Roles).WithOne().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Humans).WithOne().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Documents).WithOne().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ApiClient>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<AiProvider>().WithMany().HasForeignKey(x => x.AiProviderId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.Channel, x.ChannelConversationId });
        });
        b.Entity<StageRole>(e =>
        {
            e.HasIndex(x => new { x.StageId, x.RoleId }).IsUnique();
            e.HasOne(x => x.Role).WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StageHuman>(e =>
        {
            e.Property(x => x.ExternalId).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.Identity).HasMaxLength(300);
            e.HasIndex(x => new { x.StageId, x.ExternalId }).IsUnique();
        });
        b.Entity<StageDocument>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(60);
            e.Property(x => x.VisibleRoleIds).HasMaxLength(500);
            e.Property(x => x.ImageIds).HasMaxLength(200);
        });
        b.Entity<StageMessage>(e =>
        {
            e.HasIndex(x => new { x.StageId, x.Seq }).IsUnique();
            e.Property(x => x.SpeakerName).HasMaxLength(64);
            e.Property(x => x.ExternalId).HasMaxLength(100);
            e.HasIndex(x => new { x.StageId, x.ExternalId });
            e.Property(x => x.RetractSeenBy).HasMaxLength(500);
            e.Property(x => x.ImageIds).HasMaxLength(200);
            e.Property(x => x.OutboundError).HasMaxLength(300);
            e.HasIndex(x => x.OutboundState);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RoleVersion>(e =>
        {
            e.HasIndex(x => x.RoleId);
            e.Property(x => x.Reason).HasMaxLength(120);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StageInvite>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.StageId);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(64);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StageWhisper>(e =>
        {
            e.HasIndex(x => new { x.StageId, x.RoleId });
            e.Property(x => x.Text).HasMaxLength(500);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StageImage>(e =>
        {
            e.HasIndex(x => x.StageId);
            e.Property(x => x.MediaType).HasMaxLength(40);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<StageReport>(e =>
        {
            e.HasIndex(x => x.StageId);
            e.Property(x => x.RoleName).HasMaxLength(64);
            e.Property(x => x.Subject).HasMaxLength(120);
            e.Property(x => x.SubjectLabel).HasMaxLength(120);
            e.Property(x => x.Focus).HasMaxLength(1000);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Thought>(e =>
        {
            e.HasIndex(x => new { x.StageId, x.RoleId });
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<SelfCheck>(e =>
        {
            e.HasIndex(x => new { x.StageId, x.RoleId });
            e.Property(x => x.View).HasMaxLength(300);
            e.Property(x => x.Need).HasMaxLength(200);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PromptLog>(e =>
        {
            e.HasIndex(x => new { x.StageId, x.Id });
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Model).HasMaxLength(200);
            e.Property(x => x.Summary).HasMaxLength(200);
            e.HasOne<Stage>().WithMany().HasForeignKey(x => x.StageId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
