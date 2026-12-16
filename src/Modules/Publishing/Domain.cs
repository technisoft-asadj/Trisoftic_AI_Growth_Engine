using Microsoft.EntityFrameworkCore;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;

namespace TriSoftic.GrowthEngine.Modules.Publishing;

public enum AccountStatus { Connected, NeedsReconnect, Disconnected }
public enum AttemptStatus { Started, Succeeded, Failed, Unknown }
public enum PostSource { Provider, Manual }

/// <summary>A connected social account (a Facebook Page, a sandbox page) that a product publishes to.</summary>
public sealed class ChannelAccount : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    /// <summary>"facebook-page" or "sandbox".</summary>
    public string Provider { get; set; } = "";
    /// <summary>The content channel label this account serves, e.g. "Facebook". Content items are routed by (product, channel).</summary>
    public string Channel { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>Encrypted with ASP.NET Data Protection. Never returned by the API, never logged.</summary>
    public string TokenCipher { get; set; } = "";
    public DateTimeOffset? TokenExpiresAt { get; set; }
    public AccountStatus Status { get; set; } = AccountStatus.Connected;
    public string? LastError { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public Guid? ConnectedBy { get; set; }
    public DateTimeOffset ConnectedAt { get; set; }
}

/// <summary>One try at sending a post to a provider. The row is written before the call, so a crash mid-call leaves evidence.</summary>
public sealed class PublishingAttempt : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ContentItemId { get; set; }
    public int Version { get; set; }
    public Guid AccountId { get; set; }
    public int Number { get; set; }
    public AttemptStatus Status { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>Proof a version is live: the provider's own id. One per (item, version), which is what makes publishing idempotent.</summary>
public sealed class PublishedPost : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ContentItemId { get; set; }
    public int Version { get; set; }
    public Guid ProductId { get; set; }
    public Guid? AccountId { get; set; }
    public string ProviderPostId { get; set; } = "";
    public string? Url { get; set; }
    public PostSource Source { get; set; }
    public string? Note { get; set; }
    public Guid? RecordedBy { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
}

/// <summary>
/// What the network reported for one published post at one moment (figures are cumulative, so a series shows the post's growth).
/// A figure is null when the network did not supply it, and is never stored as zero.
/// </summary>
public sealed class PostMetricSnapshot : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid PublishedPostId { get; set; }
    public Guid ProductId { get; set; }
    public DateTimeOffset TakenAt { get; set; }
    public int? Reactions { get; set; }
    public int? Comments { get; set; }
    public int? Shares { get; set; }
    public long? Views { get; set; }
    public long? Reach { get; set; }
    public int? Clicks { get; set; }
    public string? Note { get; set; }
}

/// <summary>One figure about the Page itself (followers, views, reach, follower changes) for one day, or the reason Facebook supplied none. Null is never shown as zero.</summary>
public sealed class PageFigure : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid AccountId { get; set; }
    public Guid ProductId { get; set; }
    /// <summary>followers, page_views, page_reach, new_follows, lost_follows.</summary>
    public string Figure { get; set; } = "";
    public DateOnly Day { get; set; }
    public long? Value { get; set; }
    /// <summary>Which of Facebook's metric names answered (they get renamed). Empty when nothing did.</summary>
    public string? MetricUsed { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset MeasuredAt { get; set; }
}

public enum CommentStatus { New, Drafted, Sending, Replied, Ignored, Hidden }

/// <summary>
/// A public comment on one of our published posts, with a suggested reply and what a person decided. A reply is only ever sent after a person approved its
/// exact text (<see cref="ReplyText"/> and <see cref="RepliedBy"/>), once per comment.
/// </summary>
public sealed class PostComment : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public Guid AccountId { get; set; }
    public Guid PublishedPostId { get; set; }
    public string ProviderCommentId { get; set; } = "";
    public string? AuthorName { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset CommentedAt { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
    public CommentStatus Status { get; set; }
    /// <summary>Question, Praise, Complaint, BugReport, Spam, Abuse or Other, as judged by the AI. Empty until a reply was drafted.</summary>
    public string? Category { get; set; }
    public string? Draft { get; set; }
    public bool SuggestHide { get; set; }
    /// <summary>Facts the AI needed but the verified profile lacks, one per line.</summary>
    public string? MissingFacts { get; set; }
    public DateTimeOffset? DraftedAt { get; set; }
    public string? ReplyText { get; set; }
    public Guid? RepliedBy { get; set; }
    public DateTimeOffset? RepliedAt { get; set; }
    public string? ProviderReplyId { get; set; }
    public Guid? HiddenBy { get; set; }
    public DateTimeOffset? HiddenAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>Between the provider's consent screen and choosing which page to connect. Short-lived; the token is encrypted.</summary>
public sealed class PendingConnection : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public Guid UserId { get; set; }
    public string Provider { get; set; } = "";
    public string PagesJsonCipher { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class PublishingDbContext(DbContextOptions<PublishingDbContext> options) : DbContext(options)
{
    public const string Schema = "publishing";
    public DbSet<ChannelAccount> Accounts => Set<ChannelAccount>();
    public DbSet<PublishingAttempt> Attempts => Set<PublishingAttempt>();
    public DbSet<PublishedPost> Posts => Set<PublishedPost>();
    public DbSet<PendingConnection> Pending => Set<PendingConnection>();
    public DbSet<PostMetricSnapshot> Snapshots => Set<PostMetricSnapshot>();
    public DbSet<PageFigure> PageFigures => Set<PageFigure>();
    public DbSet<PostComment> Comments => Set<PostComment>();
    public DbSet<BoostSettings> BoostSettings => Set<BoostSettings>();
    public DbSet<Boost> Boosts => Set<Boost>();
    public DbSet<AdCampaign> AdCampaigns => Set<AdCampaign>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<ChannelAccount>(e =>
        {
            e.ToTable("channel_accounts"); e.HasKey(x => x.Id);
            e.Property(x => x.Provider).HasMaxLength(40); e.Property(x => x.Channel).HasMaxLength(60);
            e.Property(x => x.ExternalId).HasMaxLength(200); e.Property(x => x.DisplayName).HasMaxLength(300);
            e.Property(x => x.TokenCipher).HasMaxLength(8000); e.Property(x => x.LastError).HasMaxLength(1000);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.ProductId, x.Channel });
            e.HasIndex(x => new { x.Provider, x.ExternalId, x.ProductId }).IsUnique();
        });
        b.Entity<PublishingAttempt>(e =>
        {
            e.ToTable("publishing_attempts"); e.HasKey(x => x.Id);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.ContentItemId, x.Version, x.Number }).IsUnique();
        });
        b.Entity<PublishedPost>(e =>
        {
            e.ToTable("published_posts"); e.HasKey(x => x.Id);
            e.Property(x => x.ProviderPostId).HasMaxLength(300); e.Property(x => x.Url).HasMaxLength(1000); e.Property(x => x.Note).HasMaxLength(1000);
            e.Property(x => x.Source).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.ContentItemId, x.Version }).IsUnique();
            e.HasIndex(x => x.ProductId);
        });
        b.Entity<PostMetricSnapshot>(e =>
        {
            e.ToTable("post_metric_snapshots"); e.HasKey(x => x.Id);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => new { x.PublishedPostId, x.TakenAt });
            e.HasIndex(x => x.ProductId);
        });
        b.Entity<PageFigure>(e =>
        {
            e.ToTable("page_figures"); e.HasKey(x => x.Id);
            e.Property(x => x.Figure).HasMaxLength(40); e.Property(x => x.MetricUsed).HasMaxLength(80); e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.AccountId, x.Figure, x.Day }).IsUnique();
            e.HasIndex(x => x.ProductId);
        });
        b.Entity<PostComment>(e =>
        {
            e.ToTable("post_comments"); e.HasKey(x => x.Id);
            e.Property(x => x.ProviderCommentId).HasMaxLength(300); e.Property(x => x.AuthorName).HasMaxLength(300); e.Property(x => x.Text).HasMaxLength(8000);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20); e.Property(x => x.Category).HasMaxLength(20);
            e.Property(x => x.Draft).HasMaxLength(8000); e.Property(x => x.MissingFacts).HasMaxLength(2000); e.Property(x => x.ReplyText).HasMaxLength(8000);
            e.Property(x => x.ProviderReplyId).HasMaxLength(300); e.Property(x => x.Error).HasMaxLength(600);
            e.HasIndex(x => new { x.AccountId, x.ProviderCommentId }).IsUnique();
            e.HasIndex(x => new { x.ProductId, x.Status, x.CommentedAt });
        });
        b.Entity<BoostSettings>(e =>
        {
            e.ToTable("boost_settings"); e.HasKey(x => x.Id);
            e.Property(x => x.AdAccountId).HasMaxLength(30); e.Property(x => x.Countries).HasMaxLength(60); e.Property(x => x.Currency).HasMaxLength(10); e.Property(x => x.LastError).HasMaxLength(600);
            e.HasIndex(x => x.ProductId).IsUnique();
        });
        b.Entity<Boost>(e =>
        {
            e.ToTable("boosts"); e.HasKey(x => x.Id);
            e.Property(x => x.ProviderPostId).HasMaxLength(300); e.Property(x => x.AdAccountId).HasMaxLength(30); e.Property(x => x.CampaignId).HasMaxLength(40); e.Property(x => x.AdSetId).HasMaxLength(40); e.Property(x => x.AdId).HasMaxLength(40);
            e.Property(x => x.Currency).HasMaxLength(10); e.Property(x => x.Status).HasMaxLength(20); e.Property(x => x.Note).HasMaxLength(1000);
            e.HasIndex(x => new { x.ProductId, x.Status }); e.HasIndex(x => x.PublishedPostId);
        });
        b.Entity<AdCampaign>(e =>
        {
            e.ToTable("ad_campaigns"); e.HasKey(x => x.Id); e.Ignore(x => x.TotalMinor);
            e.Property(x => x.Platform).HasMaxLength(10).HasDefaultValue(AdPlatforms.Meta);
            e.Property(x => x.AdAccountId).HasMaxLength(30); e.Property(x => x.Currency).HasMaxLength(10); e.Property(x => x.Countries).HasMaxLength(60); e.Property(x => x.LinkUrl).HasMaxLength(600);
            e.Property(x => x.Strategy).HasMaxLength(4000); e.Property(x => x.Status).HasMaxLength(20); e.Property(x => x.CampaignId).HasMaxLength(40); e.Property(x => x.AdSetId).HasMaxLength(40);
            e.Property(x => x.Note).HasMaxLength(2000); e.Property(x => x.Model).HasMaxLength(100);
            e.HasIndex(x => new { x.ProductId, x.Status });
        });
        b.Entity<PendingConnection>(e =>
        {
            e.ToTable("pending_connections"); e.HasKey(x => x.Id);
            e.Property(x => x.Provider).HasMaxLength(120);
        });
    }
}
