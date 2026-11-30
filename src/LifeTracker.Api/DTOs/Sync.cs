using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace LifeTracker.Api.DTOs;

public enum MutationOperation { Create, Update, Delete }

public sealed record SyncMutation(Guid MutationId, [Required, MaxLength(60)] string EntityType,
    Guid EntityId, MutationOperation Operation, [Range(0, long.MaxValue)] long BaseVersion,
    JsonElement? Payload, DateTimeOffset? ClientTimestamp, Guid DeviceId);

public sealed record SyncPush([Required, MinLength(1), MaxLength(50)] SyncMutation[] Mutations);
public sealed record MutationResult(Guid MutationId, bool Applied, JsonElement? Data,
    string? ErrorCode = null, string? Detail = null);
public sealed record SyncItem(long Cursor, Guid EntityId, string EntityType, long Version, bool Deleted, JsonElement Payload);
public sealed record SyncPage(IReadOnlyList<SyncItem> Items, long NextCursor, bool HasMore);
public sealed record SyncStatus(long LatestCursor, Guid DeviceId, DateTimeOffset ServerTime);
