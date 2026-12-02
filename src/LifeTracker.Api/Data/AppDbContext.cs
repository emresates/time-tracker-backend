using System.Text.Json;
using LifeTracker.Api.Common;
using LifeTracker.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;

namespace LifeTracker.Api.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AccountToken> AccountTokens => Set<AccountToken>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectTask> Tasks => Set<ProjectTask>();
    public DbSet<TimeEntry> TimeEntries => Set<TimeEntry>();
    public DbSet<TimerSession> Timers => Set<TimerSession>();
    public DbSet<TimerSegment> TimerSegments => Set<TimerSegment>();
    public DbSet<PlannerItem> PlannerItems => Set<PlannerItem>();
    public DbSet<PlannerSeries> PlannerSeries => Set<PlannerSeries>();
    public DbSet<PlannerOccurrence> PlannerOccurrences => Set<PlannerOccurrence>();
    public DbSet<DayTemplate> DayTemplates => Set<DayTemplate>();
    public DbSet<PomodoroSession> PomodoroSessions => Set<PomodoroSession>();
    public DbSet<Goal> Goals => Set<Goal>();
    public DbSet<RevenueCatEvent> RevenueCatEvents => Set<RevenueCatEvent>();
    public DbSet<SyncChange> SyncChanges => Set<SyncChange>();
    public DbSet<MutationReceipt> MutationReceipts => Set<MutationReceipt>();
    public DbSet<AccountThrottleEntry> AccountThrottles => Set<AccountThrottleEntry>();
    public DbSet<EmailOutboxMessage> EmailOutbox => Set<EmailOutboxMessage>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.HasIndex(x => x.NormalizedEmail).IsUnique();
            e.Property(x => x.NormalizedEmail).HasMaxLength(254);
            e.Property(x => x.Email).HasMaxLength(254);
            e.Property(x => x.Username).HasMaxLength(40);
            e.Property(x => x.DisplayName).HasMaxLength(100);
            e.Property(x => x.AvatarUrl).HasMaxLength(2048);
            e.Property(x => x.TimeZone).HasMaxLength(100);
            e.Property(x => x.Language).HasMaxLength(35);
            e.Property(x => x.PremiumProductId).HasMaxLength(200);
        });
        // Not tied to users: an event id is kept even when the event matched no account.
        model.Entity<RevenueCatEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(200);
            e.HasIndex(x => x.ReceivedAt);
        });
        model.Entity<UserSettings>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasOne<User>().WithOne().HasForeignKey<UserSettings>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<Session>(e =>
        {
            e.Property(x => x.DeviceName).HasMaxLength(100);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.DeviceId }).IsUnique().HasFilter("\"RevokedAt\" IS NULL");
        });
        model.Entity<RefreshToken>(e =>
        {
            e.Property(x => x.Hash).HasMaxLength(64);
            e.HasIndex(x => x.Hash).IsUnique();
            e.HasOne<Session>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<AccountToken>(e =>
        {
            e.Property(x => x.Hash).HasMaxLength(64);
            e.HasIndex(x => x.Hash).IsUnique();
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        // Not tied to users: throttle rows exist for unknown addresses too.
        model.Entity<AccountThrottleEntry>(e =>
        {
            e.ToTable("AccountThrottles");
            e.HasKey(x => new { x.Scope, x.KeyHash });
            e.Property(x => x.KeyHash).HasMaxLength(64);
            e.HasIndex(x => x.ExpiresAt);
        });
        model.Entity<EmailOutboxMessage>(e =>
        {
            e.ToTable("EmailOutbox");
            e.Property(x => x.Recipient).HasMaxLength(254);
            e.Property(x => x.Body).HasMaxLength(2048);
            e.Property(x => x.LastError).HasMaxLength(500);
            e.HasIndex(x => x.NextAttemptAt).HasFilter("\"SentAt\" IS NULL AND \"FailedAt\" IS NULL");
            e.HasIndex(x => x.CreatedAt);
        });

        var categories = Owned<Category>(model);
        Describable(categories);
        categories.HasOne<Category>().WithMany()
            .HasForeignKey(x => new { x.UserId, x.ParentCategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var projects = Owned<Project>(model);
        Describable(projects);
        projects.Property(x => x.HourlyRate).HasPrecision(12, 2);
        projects.Property(x => x.Currency).HasMaxLength(3).IsFixedLength();
        projects.ToTable(t => t.HasCheckConstraint("CK_Projects_HourlyRate",
            "\"HourlyRate\" IS NULL OR (\"HourlyRate\" BETWEEN 0 AND 1000000 AND \"Currency\" IS NOT NULL)"));
        projects.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var tasks = Owned<ProjectTask>(model);
        tasks.Property(x => x.Title).HasMaxLength(200);
        tasks.Property(x => x.Description).HasMaxLength(4000);
        tasks.HasAlternateKey(x => new { x.UserId, x.ProjectId, x.Id });
        tasks.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        tasks.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId, x.ParentTaskId })
            .HasPrincipalKey(x => new { x.UserId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var entries = Owned<TimeEntry>(model);
        entries.Property(x => x.Description).HasMaxLength(4000);
        entries.HasIndex(x => new { x.UserId, x.StartedAt });
        entries.ToTable(t => t.HasCheckConstraint("CK_TimeEntries_Duration",
            "\"EndedAt\" >= \"StartedAt\" AND \"DurationSeconds\" >= 0 AND \"DurationSeconds\" <= extract(epoch from (\"EndedAt\" - \"StartedAt\"))"));
        entries.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        entries.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        entries.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId, x.ProjectTaskId })
            .HasPrincipalKey(x => new { x.UserId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var timers = Owned<TimerSession>(model);
        timers.Property(x => x.Description).HasMaxLength(4000);
        timers.HasIndex(x => x.UserId).IsUnique().HasFilter("\"Status\" IN (0, 1)");
        timers.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        timers.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        timers.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId, x.ProjectTaskId })
            .HasPrincipalKey(x => new { x.UserId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        timers.HasOne<TimeEntry>().WithMany().HasForeignKey(x => new { x.UserId, x.TimeEntryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        model.Entity<TimerSegment>(e =>
        {
            e.HasOne<TimerSession>().WithMany().HasForeignKey(x => x.TimerSessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.TimerSessionId).IsUnique().HasFilter("\"EndedAt\" IS NULL");
        });
        var plannerItems = Owned<PlannerItem>(model);
        plannerItems.HasIndex(x => new { x.UserId, x.Date });
        plannerItems.Property(x => x.Title).HasMaxLength(120);
        plannerItems.Property(x => x.Notes).HasMaxLength(2000);
        plannerItems.Property(x => x.Color).HasMaxLength(20);
        plannerItems.ToTable(t => t.HasCheckConstraint("CK_PlannerItems_Block",
            "\"StartMinute\" BETWEEN 0 AND 1439 AND \"DurationMinutes\" BETWEEN 5 AND 1440"));
        plannerItems.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        plannerItems.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var plannerSeries = Owned<PlannerSeries>(model);
        plannerSeries.HasIndex(x => new { x.UserId, x.StartDate });
        plannerSeries.Property(x => x.Title).HasMaxLength(120);
        plannerSeries.Property(x => x.Notes).HasMaxLength(2000);
        plannerSeries.Property(x => x.Color).HasMaxLength(20);
        plannerSeries.ToTable(t =>
        {
            t.HasCheckConstraint("CK_PlannerSeries_Block",
                "\"StartMinute\" BETWEEN 0 AND 1439 AND \"DurationMinutes\" BETWEEN 5 AND 1440");
            t.HasCheckConstraint("CK_PlannerSeries_Rule",
                "\"Interval\" BETWEEN 1 AND 365 AND (\"Count\" IS NULL OR \"Count\" BETWEEN 1 AND 10000) AND (\"Until\" IS NULL OR \"Until\" >= \"StartDate\")");
        });
        plannerSeries.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        plannerSeries.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var occurrences = Owned<PlannerOccurrence>(model);
        occurrences.HasIndex(x => new { x.UserId, x.SeriesId, x.Date }).IsUnique().HasFilter("\"DeletedAt\" IS NULL");
        occurrences.Property(x => x.Title).HasMaxLength(120);
        occurrences.HasOne<PlannerSeries>().WithMany().HasForeignKey(x => new { x.UserId, x.SeriesId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        // Blocks live in one jsonb column: they are only read and written with their template.
        var templates = Owned<DayTemplate>(model);
        templates.HasIndex(x => new { x.UserId, x.Name });
        templates.Property(x => x.Name).HasMaxLength(60);
        templates.OwnsMany(x => x.Blocks, b => b.ToJson());

        var pomodoro = Owned<PomodoroSession>(model);
        pomodoro.Property(x => x.Description).HasMaxLength(4000);
        pomodoro.HasIndex(x => new { x.UserId, x.StartedAt });
        pomodoro.ToTable(t =>
        {
            t.HasCheckConstraint("CK_PomodoroSessions_Interval",
                "\"EndedAt\" > \"StartedAt\" AND \"EndedAt\" - \"StartedAt\" <= interval '7 days' AND \"FocusSeconds\" BETWEEN 0 AND 604800 AND \"BreakSeconds\" BETWEEN 0 AND 604800 " +
                "AND \"FocusSeconds\" + \"BreakSeconds\" <= extract(epoch from (\"EndedAt\" - \"StartedAt\")) + 60");
            t.HasCheckConstraint("CK_PomodoroSessions_Rounds",
                "\"CompletedRounds\" BETWEEN 0 AND 1000 AND \"InterruptedRounds\" BETWEEN 0 AND 1000");
            t.HasCheckConstraint("CK_PomodoroSessions_Settings",
                "\"FocusMinutes\" BETWEEN 1 AND 180 AND \"ShortBreakMinutes\" BETWEEN 1 AND 60 AND \"LongBreakMinutes\" BETWEEN 1 AND 120");
        });
        pomodoro.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        pomodoro.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        pomodoro.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId, x.ProjectTaskId })
            .HasPrincipalKey(x => new { x.UserId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var goals = Owned<Goal>(model);
        goals.Property(x => x.Title).HasMaxLength(80);
        goals.Property(x => x.Color).HasMaxLength(20);
        goals.ToTable(t =>
        {
            t.HasCheckConstraint("CK_Goals_Target",
                "\"TargetMinutes\" >= 1 AND \"TargetMinutes\" <= CASE WHEN \"Period\" = 0 THEN 1440 ELSE 10080 END");
            t.HasCheckConstraint("CK_Goals_Link", "\"CategoryId\" IS NULL OR \"ProjectId\" IS NULL");
        });
        goals.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        goals.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        model.Entity<SyncChange>(e =>
        {
            e.HasKey(x => x.Cursor);
            e.Property(x => x.Cursor).UseIdentityAlwaysColumn();
            e.HasIndex(x => new { x.UserId, x.Cursor });
            // Compaction looks up newer changes of the same entity and walks old changes by age.
            e.HasIndex(x => new { x.UserId, x.EntityType, x.EntityId, x.Cursor });
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.EntityType).HasMaxLength(60);
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<MutationReceipt>(e =>
        {
            e.HasKey(x => new { x.UserId, x.MutationId });
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Result).HasColumnType("jsonb");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static EntityTypeBuilder<T> Owned<T>(ModelBuilder model) where T : class, IUserRecord
    {
        var entity = model.Entity<T>();
        entity.HasKey(x => x.Id);
        entity.Property(x => x.Id).ValueGeneratedNever();
        entity.HasAlternateKey(x => new { x.UserId, x.Id });
        entity.Property(x => x.Version).IsConcurrencyToken();
        entity.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        return entity;
    }

    // Length backstops for the request limits in CategoryInput and ProjectInput.
    private static void Describable<T>(EntityTypeBuilder<T> entity) where T : class
    {
        entity.Property<string>("Name").HasMaxLength(120);
        entity.Property<string?>("Description").HasMaxLength(4000);
        entity.Property<string?>("Color").HasMaxLength(20);
        entity.Property<string?>("Icon").HasMaxLength(80);
    }

    // Every mutation for a given user holds the same transaction lock until commit.
    // This also makes cursor allocation commit-ordered for that user's change feed.
    public async Task<IDbContextTransaction> BeginUserWriteAsync(Guid userId, CancellationToken ct)
    {
        var transaction = await Database.BeginTransactionAsync(ct);
        try
        {
            await Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({userId.ToString()}, 721950))", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public void RecordChange<T>(IUserRecord record, Func<T> dto, DateTimeOffset now)
    {
        if (Database.CurrentTransaction is null)
            throw new InvalidOperationException("Change recording requires a user write transaction.");

        if (record.Version == 0)
            record.CreatedAt = now;
        record.UpdatedAt = now;
        record.Version++;
        // Callers map the DTO after assigning the next version and audit fields.
        SyncChanges.Add(new SyncChange
        {
            UserId = record.UserId,
            EntityId = record.Id,
            EntityType = record.GetType().Name,
            Version = record.Version,
            Deleted = record.DeletedAt.HasValue,
            CreatedAt = now,
            Payload = JsonSerializer.Serialize(record.DeletedAt.HasValue ? (object)new { record.Id, record.DeletedAt } : dto()!, ApiJson.Options)
        });
    }
}
