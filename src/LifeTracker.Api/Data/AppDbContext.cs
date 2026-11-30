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
    public DbSet<SyncChange> SyncChanges => Set<SyncChange>();
    public DbSet<MutationReceipt> MutationReceipts => Set<MutationReceipt>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.HasIndex(x => x.NormalizedEmail).IsUnique();
            e.Property(x => x.NormalizedEmail).HasMaxLength(254);
            e.Property(x => x.Email).HasMaxLength(254);
        });
        model.Entity<UserSettings>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasOne<User>().WithOne().HasForeignKey<UserSettings>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<Session>(e =>
        {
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

        var categories = Owned<Category>(model);
        categories.HasOne<Category>().WithMany()
            .HasForeignKey(x => new { x.UserId, x.ParentCategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var projects = Owned<Project>(model);
        projects.HasOne<Category>().WithMany().HasForeignKey(x => new { x.UserId, x.CategoryId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var tasks = Owned<ProjectTask>(model);
        tasks.HasAlternateKey(x => new { x.UserId, x.ProjectId, x.Id });
        tasks.HasOne<Project>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId })
            .HasPrincipalKey(x => new { x.UserId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        tasks.HasOne<ProjectTask>().WithMany().HasForeignKey(x => new { x.UserId, x.ProjectId, x.ParentTaskId })
            .HasPrincipalKey(x => new { x.UserId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);

        var entries = Owned<TimeEntry>(model);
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
        model.Entity<SyncChange>(e =>
        {
            e.HasKey(x => x.Cursor);
            e.Property(x => x.Cursor).UseIdentityAlwaysColumn();
            e.HasIndex(x => new { x.UserId, x.Cursor });
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<MutationReceipt>(e =>
        {
            e.HasKey(x => new { x.UserId, x.MutationId });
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
            Payload = JsonSerializer.Serialize(record.DeletedAt.HasValue ? (object)new { record.Id, record.DeletedAt } : dto()!, ApiJson.Options)
        });
    }
}
