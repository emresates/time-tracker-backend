using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using LifeTracker.Api.Authentication;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using LifeTracker.Api.Synchronization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using Xunit;

namespace LifeTracker.IntegrationTests;

public sealed class ApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer database = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("lifetracker").WithUsername("lifetracker").WithPassword(Guid.NewGuid().ToString()).Build();
    private readonly Dictionary<string, string?> previous = new();
    public WebApplicationFactory<Program> App { get; private set; } = null!;
    public TestClock Clock { get; } = new();
    public TestMailbox Mail { get; } = new();
    public TestRevenueCat RevenueCat { get; } = new();
    public const string WebhookAuthorization = "Bearer integration-webhook-secret";

    public async Task InitializeAsync()
    {
        await database.StartAsync();
        SetEnvironment("ConnectionStrings__DefaultConnection", database.GetConnectionString());
        SetEnvironment("Jwt__Issuer", "integration-tests");
        SetEnvironment("Jwt__Audience", "integration-tests");
        SetEnvironment("Jwt__SigningKey", TokenIssuer.NewSecret());
        SetEnvironment("Email__Host", "smtp.invalid");
        SetEnvironment("Email__FromAddress", "noreply@example.com");
        SetEnvironment("Email__PublicBaseUrl", "https://links.example.com");
        SetEnvironment("AppLinks__AppleAppId", "ABCDE12345.com.example.lifetracker");
        SetEnvironment("AppLinks__AndroidPackage", "com.example.lifetracker");
        SetEnvironment("AppLinks__AndroidSha256Fingerprints", "AA:BB:CC");
        SetEnvironment("RevenueCat__WebhookAuthorization", WebhookAuthorization);
        App = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Development")
            .ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
                services.Replace(ServiceDescriptor.Singleton<IEmailTransport>(Mail));
                services.AddHttpClient<RevenueCatClient>().ConfigurePrimaryHttpMessageHandler(() => RevenueCat);
                // Tokens are issued on the test clock, so their lifetime must be checked on it too; otherwise every
                // login after a test advances the clock gets a token that is "not valid yet" by the real clock.
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.TokenValidationParameters.LifetimeValidator = (notBefore, expires, _, parameters) =>
                    {
                        var now = Clock.GetUtcNow().UtcDateTime;
                        return (notBefore is null || notBefore <= now + parameters.ClockSkew)
                            && (expires is null || expires >= now - parameters.ClockSkew);
                    });
            }));
        await using var scope = App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    }

    /// <summary>A client whose requests come from the given address, so tests do not share the per-IP auth budget.</summary>
    public HttpClient CreateClient(IPAddress address) =>
        new(App.Server.CreateHandler(context => context.Connection.RemoteIpAddress = address)) { BaseAddress = App.Server.BaseAddress };

    public async Task DisposeAsync()
    {
        if (App is not null)
            await App.DisposeAsync();
        foreach (var setting in previous)
            Environment.SetEnvironmentVariable(setting.Key, setting.Value);
        await database.DisposeAsync();
    }

    private void SetEnvironment(string key, string value)
    {
        previous[key] = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, value);
    }
}

/// <summary>Captures queued account emails; tests await the next message for an address.</summary>
public sealed class TestMailbox : IEmailTransport
{
    private readonly ConcurrentDictionary<string, Channel<OutgoingEmail>> boxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> failures = new(StringComparer.OrdinalIgnoreCase);

    public Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        while (failures.TryGetValue(email.To, out var remaining) && remaining > 0)
            if (failures.TryUpdate(email.To, remaining - 1, remaining))
                throw new InvalidOperationException("Simulated SMTP failure.");
        Box(email.To).Writer.TryWrite(email);
        return Task.CompletedTask;
    }

    /// <summary>Makes the next <paramref name="count"/> deliveries to the address fail.</summary>
    public void FailNext(string address, int count) => failures[address] = count;

    public int Count(string address) => Box(address).Reader.Count;

    public async Task<OutgoingEmail> NextAsync(string address)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await Box(address).Reader.ReadAsync(timeout.Token);
    }

    public bool IsEmpty(string address) => Box(address).Reader.Count == 0;

    private Channel<OutgoingEmail> Box(string address) => boxes.GetOrAdd(address, _ => Channel.CreateUnbounded<OutgoingEmail>());
}

public sealed class TestClock : TimeProvider
{
    private readonly DateTimeOffset epoch = DateTimeOffset.UtcNow;
    private long seconds;

    public override DateTimeOffset GetUtcNow() => epoch.AddSeconds(Interlocked.Read(ref seconds));
    public void Advance(long value) => Interlocked.Add(ref seconds, value);
}

public sealed class ApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private const string Password = "test-long-password";
    private static readonly JsonSerializerOptions Json = ApiJson.Options;

    [Fact]
    public async Task OpenApiAdvertisesBearerAuthenticationAndReadinessUsesPostgres()
    {
        using var client = fixture.App.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = openApi.RootElement.GetProperty("paths");
        var timer = paths.GetProperty("/api/v1/timer/active").GetProperty("get");
        Assert.True(timer.GetProperty("security")[0].TryGetProperty("Bearer", out _));
        var login = paths.GetProperty("/api/v1/auth/login").GetProperty("post");
        Assert.False(login.TryGetProperty("security", out _));
    }

    [Fact]
    public async Task RefreshReuseRevokesTheWholeSession()
    {
        using var client = fixture.App.CreateClient();
        var original = await LoginNewAsync(client, Guid.NewGuid());
        var rotated = await PostAsync<TokenPair>(client, "auth/refresh", new TokenRequest(original.RefreshToken));
        Assert.NotEqual(original.RefreshToken, rotated.RefreshToken);
        fixture.Clock.Advance((long)AccountsService.RefreshRetryWindow.TotalSeconds + 1);
        var replay = await client.PostAsJsonAsync("api/v1/auth/refresh", new TokenRequest(original.RefreshToken), Json);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rotated.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("api/v1/users/me")).StatusCode);
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotNull((await db.Sessions.SingleAsync(x => x.Id == original.SessionId)).RevokedAt);
        Assert.Equal(2, await db.RefreshTokens.CountAsync(x => x.SessionId == original.SessionId));
        Assert.False(await db.RefreshTokens.AnyAsync(x => x.Hash == original.RefreshToken || x.Hash == rotated.RefreshToken));
    }

    [Fact]
    public async Task NestedResourcesAreOwnedAndAccountDeletionRemovesTheGraph()
    {
        using var owner = fixture.App.CreateClient();
        using var other = fixture.App.CreateClient();
        await LoginNewAsync(owner, Guid.NewGuid());
        await LoginNewAsync(other, Guid.NewGuid());
        var profile = await ReadAsync<Profile>(await owner.GetAsync("api/v1/users/me"));
        var category = await PostAsync<CategoryView>(owner, "categories", new CreateResource<CategoryInput>(null, new("Focus")));
        var child = await PostAsync<CategoryView>(owner, "categories",
            new CreateResource<CategoryInput>(null, new("Development", ParentCategoryId: category.Id)));
        var cycle = await owner.PutAsJsonAsync($"api/v1/categories/{category.Id}",
            new UpdateResource<CategoryInput>(category.Version, new("Focus", ParentCategoryId: child.Id)), Json);
        Assert.Equal(HttpStatusCode.BadRequest, cycle.StatusCode);
        var page = await ReadAsync<Page<CategoryView>>(await owner.GetAsync("api/v1/categories?search=develop"));
        Assert.Equal(child.Id, Assert.Single(page.Items).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"api/v1/categories/{category.Id}")).StatusCode);
        var foreign = await other.PostAsJsonAsync("api/v1/projects",
            new CreateResource<ProjectInput>(null, new("Foreign", CategoryId: category.Id)), Json);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        var project = await PostAsync<ProjectView>(owner, "projects",
            new CreateResource<ProjectInput>(null, new("Backend", CategoryId: child.Id, EstimatedDurationSeconds: 1800)));
        var task = await PostAsync<TaskView>(owner, "tasks",
            new CreateResource<TaskInput>(null, new("API", project.Id, Status: LifeTracker.Api.Models.TaskStatus.Completed)));
        var now = fixture.Clock.GetUtcNow();
        var entry = await PostAsync<TimeEntryView>(owner, "time-entries", new CreateResource<TimeEntryInput>(null,
            new(now.AddMinutes(-10), now.AddMinutes(-5), new(ProjectTaskId: task.Id))));
        Assert.Equal(project.Id, entry.Activity.ProjectId);
        var summary = await ReadAsync<ProjectSummary>(await owner.GetAsync($"api/v1/projects/{project.Id}/summary"));
        Assert.Equal(300, summary.DurationSeconds);
        Assert.Equal(100, summary.ProgressPercent);
        Assert.Equal(-1500, summary.EstimateVarianceSeconds);
        var invalid = await owner.PostAsJsonAsync("api/v1/time-entries",
            new CreateResource<TimeEntryInput>(null, new(now, now.AddSeconds(5), new())), Json);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using var deletion = new HttpRequestMessage(HttpMethod.Delete, "api/v1/users/me")
        {
            Content = JsonContent.Create(new DeleteAccountRequest(Password), options: Json)
        };
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(deletion)).StatusCode);
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Users.AnyAsync(x => x.Id == profile.Id));
        Assert.False(await db.UserSettings.AnyAsync(x => x.UserId == profile.Id));
        Assert.False(await db.Categories.AnyAsync(x => x.UserId == profile.Id));
        Assert.False(await db.Projects.AnyAsync(x => x.UserId == profile.Id));
        Assert.False(await db.Tasks.AnyAsync(x => x.UserId == profile.Id));
        Assert.False(await db.TimeEntries.AnyAsync(x => x.UserId == profile.Id));
        Assert.False(await db.Sessions.AnyAsync(x => x.UserId == profile.Id));
        Assert.False(await db.SyncChanges.AnyAsync(x => x.UserId == profile.Id));
    }

    [Fact]
    public async Task ConcurrentStartAndStopCreateExactlyOneEntryAndExcludePausedTime()
    {
        using var client = fixture.App.CreateClient();
        await LoginNewAsync(client, Guid.NewGuid());
        var starts = await Task.WhenAll(
            client.PostAsJsonAsync("api/v1/timer/start", new TimerStart(Guid.NewGuid(), Guid.NewGuid(), new()), Json),
            client.PostAsJsonAsync("api/v1/timer/start", new TimerStart(Guid.NewGuid(), Guid.NewGuid(), new()), Json));
        var timer = await ReadAsync<TimerView>(Assert.Single(starts, x => x.IsSuccessStatusCode));
        Assert.Equal(HttpStatusCode.Conflict, Assert.Single(starts, x => !x.IsSuccessStatusCode).StatusCode);
        fixture.Clock.Advance(40);
        var paused = await PostAsync<TimerView>(client, "timer/pause", new TimerCommand(timer.Id, Guid.NewGuid(), timer.Version));
        fixture.Clock.Advance(120);
        var active = await ReadAsync<TimerView>(await client.GetAsync("api/v1/timer/active"));
        Assert.Equal(40, active.ElapsedSeconds);
        Assert.Null(active.RunningSince);
        var resumed = await PostAsync<TimerView>(client, "timer/resume", new TimerCommand(timer.Id, Guid.NewGuid(), paused.Version));
        fixture.Clock.Advance(20);
        var stop = new TimerCommand(timer.Id, Guid.NewGuid(), resumed.Version);
        var results = await Task.WhenAll(
            PostAsync<TimerView>(client, "timer/stop", stop),
            PostAsync<TimerView>(client, "timer/stop", stop),
            PostAsync<TimerView>(client, "timer/stop", stop with { MutationId = Guid.NewGuid() }));
        Assert.All(results, x => Assert.Equal(results[0].TimeEntryId, x.TimeEntryId));
        Assert.All(results, x => Assert.Equal(60, x.ElapsedSeconds));
        Assert.Null(await ReadAsync<TimerView?>(await client.GetAsync("api/v1/timer/active")));
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Timers.SingleAsync(x => x.Id == timer.Id);
        Assert.Equal(1, await db.TimeEntries.CountAsync(x => x.UserId == stored.UserId));
        Assert.Equal(2, await db.TimerSegments.CountAsync(x => x.TimerSessionId == timer.Id));
        Assert.Equal(60, (await db.TimeEntries.FindAsync(results[0].TimeEntryId))!.DurationSeconds);
    }

    [Fact]
    public async Task SyncRetriesConflictsAndTombstonesAcrossDevices()
    {
        using var first = fixture.App.CreateClient();
        using var second = fixture.App.CreateClient();
        var firstDevice = Guid.NewGuid();
        var secondDevice = Guid.NewGuid();
        var email = NewEmail();
        await LoginNewAsync(first, firstDevice, email);
        await LoginAsync(second, secondDevice, email);
        var id = Guid.NewGuid();
        var create = new SyncMutation(Guid.NewGuid(), "Category", id, MutationOperation.Create, 0,
            JsonSerializer.SerializeToElement(new CategoryInput("Health"), Json), null, firstDevice);
        var duplicates = await PushAsync(first, create, create);
        Assert.Equal(2, duplicates.Length);
        Assert.True(JsonElement.DeepEquals(duplicates[0].Data!.Value, duplicates[1].Data!.Value));
        var result = duplicates[0];
        async Task<SyncPage> Pull(long after) => await ReadAsync<SyncPage>(
            await second.GetAsync($"api/v1/sync/pull?after={after}&pageSize=1"));
        Assert.True(result.Applied);
        var initial = await Pull(0);
        Assert.Equal(id, Assert.Single(initial.Items).EntityId);
        Assert.False(initial.HasMore);
        var update = create with
        {
            MutationId = Guid.NewGuid(), BaseVersion = 1, DeviceId = secondDevice, Operation = MutationOperation.Update,
            Payload = JsonSerializer.SerializeToElement(new CategoryInput("Exercise"), Json)
        };
        Assert.True(Assert.Single(await PushAsync(second, update)).Applied);
        var stale = update with { MutationId = Guid.NewGuid(), DeviceId = firstDevice };
        Assert.Equal("version_conflict", Assert.Single(await PushAsync(first, stale)).ErrorCode);
        var deletion = stale with { MutationId = Guid.NewGuid(), BaseVersion = 2, Operation = MutationOperation.Delete, Payload = null };
        Assert.True(Assert.Single(await PushAsync(first, deletion)).Applied);
        var updated = await Pull(initial.NextCursor);
        Assert.Equal(2, Assert.Single(updated.Items).Version);
        Assert.True(updated.HasMore);
        var deleted = await Pull(updated.NextCursor);
        Assert.True(Assert.Single(deleted.Items).Deleted);
        Assert.Equal(3, deleted.Items[0].Version);
        Assert.Empty((await Pull(deleted.NextCursor)).Items);
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(3, await db.SyncChanges.CountAsync(x => x.EntityId == id));
        Assert.NotNull((await db.Categories.FindAsync(id))!.DeletedAt);
    }

    [Fact]
    public async Task PlannerSeriesOccurrencesSyncReviveAndCascade()
    {
        using var owner = fixture.App.CreateClient();
        using var other = fixture.App.CreateClient();
        var device = Guid.NewGuid();
        await LoginNewAsync(owner, device);
        var otherDevice = Guid.NewGuid();
        await LoginNewAsync(other, otherDevice);
        var start = await ReadAsync<SyncStatus>(await owner.GetAsync("api/v1/sync/status"));
        SyncMutation Mutation(string type, Guid id, MutationOperation operation, long version, object? payload) =>
            new(Guid.NewGuid(), type, id, operation, version,
                payload is null ? null : JsonSerializer.SerializeToElement(payload, Json), null, device);

        var seriesId = Guid.NewGuid();
        var monday = new DateOnly(2026, 12, 7);
        var series = new PlannerSeriesInput("Spor", monday, 18 * 60, 60,
            new(RecurrenceFrequency.Weekly, 1, [5, 1, 3, 1]), Color: "green");
        var created = Assert.Single(await PushAsync(owner, Mutation("PlannerSeries", seriesId, MutationOperation.Create, 0, series)));
        Assert.True(created.Applied, created.Detail);
        var view = created.Data!.Value.Deserialize<PlannerSeriesView>(Json)!;
        Assert.Equal([1, 3, 5], view.Data.Rule.ByWeekday!);
        Assert.Equal("Weekly", created.Data!.Value.GetProperty("data").GetProperty("rule").GetProperty("frequency").GetString());
        Assert.Equal("2026-12-07", created.Data!.Value.GetProperty("data").GetProperty("startDate").GetString());

        // A weekly rule without days repeats on the start weekday; daily rules cannot carry days; UNTIL cannot precede the start.
        var defaults = await PostAsync<PlannerSeriesView>(owner, "planner/series", new CreateResource<PlannerSeriesInput>(null,
            new("Toplantı", monday, 600, 60, new(RecurrenceFrequency.Weekly))));
        Assert.Equal([1], defaults.Data.Rule.ByWeekday!);
        var invalid = await PushAsync(owner,
            Mutation("PlannerSeries", Guid.NewGuid(), MutationOperation.Create, 0, series with { Rule = new(RecurrenceFrequency.Daily, 1, [1]) }),
            Mutation("PlannerSeries", Guid.NewGuid(), MutationOperation.Create, 0, series with { Rule = new(RecurrenceFrequency.Daily, Until: monday.AddDays(-1)) }),
            Mutation("PlannerItem", Guid.NewGuid(), MutationOperation.Create, 0, new PlannerItemInput("  ", monday, 600, 30)),
            Mutation("PlannerItem", Guid.NewGuid(), MutationOperation.Create, 0, new PlannerItemInput("Late", monday, 1440, 30)));
        Assert.All(invalid, x => Assert.Equal("validation_error", x.ErrorCode));

        var occurrenceId = Guid.NewGuid();
        var done = new PlannerOccurrenceInput(seriesId, monday.AddDays(2), Completed: true, StartMinute: 19 * 60);
        Assert.True(Assert.Single(await PushAsync(owner, Mutation("PlannerOccurrence", occurrenceId, MutationOperation.Create, 0, done))).Applied);
        var early = await PushAsync(owner, Mutation("PlannerOccurrence", Guid.NewGuid(), MutationOperation.Create, 0, done with { Date = monday.AddDays(-7) }));
        Assert.Equal("validation_error", Assert.Single(early).ErrorCode);
        var duplicate = await PushAsync(owner, Mutation("PlannerOccurrence", Guid.NewGuid(), MutationOperation.Create, 0, done));
        Assert.Equal("duplicate_resource", Assert.Single(duplicate).ErrorCode);

        // Deleting and re-creating the same (deterministic) occurrence id revives the row with a higher version.
        Assert.True(Assert.Single(await PushAsync(owner, Mutation("PlannerOccurrence", occurrenceId, MutationOperation.Delete, 1, null))).Applied);
        var revived = Assert.Single(await PushAsync(owner, Mutation("PlannerOccurrence", occurrenceId, MutationOperation.Create, 0, done with { Skipped = true })));
        Assert.True(revived.Applied, revived.Detail);
        Assert.Equal(3, revived.Data!.Value.GetProperty("version").GetInt64());

        var item = await PostAsync<PlannerItemView>(owner, "planner/items", new CreateResource<PlannerItemInput>(null,
            new("Kitap", monday, 22 * 60, 30, Notes: "  ")));
        Assert.Null(item.Data.Notes);
        var window = await ReadAsync<Page<PlannerItemView>>(await owner.GetAsync("api/v1/planner/items?from=2026-12-07&to=2026-12-07"));
        Assert.Equal(item.Id, Assert.Single(window.Items).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"api/v1/planner/series/{seriesId}")).StatusCode);
        var foreign = await PushAsync(other, new SyncMutation(Guid.NewGuid(), "PlannerOccurrence", Guid.NewGuid(), MutationOperation.Create, 0,
            JsonSerializer.SerializeToElement(done, Json), null, otherDevice));
        Assert.Equal("not_found", Assert.Single(foreign).ErrorCode);

        // Deleting the series tombstones its occurrence changes in the same transaction.
        Assert.True(Assert.Single(await PushAsync(owner, Mutation("PlannerSeries", seriesId, MutationOperation.Delete, 1, null))).Applied);
        var feed = await ReadAsync<SyncPage>(await owner.GetAsync($"api/v1/sync/pull?after={start.LatestCursor}&pageSize=250"));
        var last = feed.Items.Where(x => x.EntityId == occurrenceId).MaxBy(x => x.Cursor)!;
        Assert.True(last.Deleted);
        Assert.Equal("PlannerOccurrence", last.EntityType);
        Assert.Contains(feed.Items, x => x.EntityId == seriesId && x.Deleted);
        var orphan = await PushAsync(owner, Mutation("PlannerOccurrence", Guid.NewGuid(), MutationOperation.Create, 0, done with { Date = monday.AddDays(4) }));
        Assert.Equal("not_found", Assert.Single(orphan).ErrorCode);
    }

    [Fact]
    public async Task PomodoroSessionsSyncValidateReviveAndStayPrivate()
    {
        using var owner = fixture.App.CreateClient();
        using var other = fixture.App.CreateClient();
        var device = Guid.NewGuid();
        await LoginNewAsync(owner, device);
        await LoginNewAsync(other, Guid.NewGuid());
        var start = await ReadAsync<SyncStatus>(await owner.GetAsync("api/v1/sync/status"));
        SyncMutation Mutation(Guid id, MutationOperation operation, long version, object? payload) =>
            new(Guid.NewGuid(), "PomodoroSession", id, operation, version,
                payload is null ? null : JsonSerializer.SerializeToElement(payload, Json), null, device);

        var project = await PostAsync<ProjectView>(owner, "projects", new CreateResource<ProjectInput>(null, new("Odak")));
        var task = await PostAsync<TaskView>(owner, "tasks", new CreateResource<TaskInput>(null, new("Okuma", project.Id)));
        var now = fixture.Clock.GetUtcNow();
        var id = Guid.NewGuid();
        var session = new PomodoroSessionInput(now.AddMinutes(-60), now.AddMinutes(-5), 3000, 300, 2, 1, 25, 5, 15,
            ProjectTaskId: task.Id, Description: "Kitap");
        var created = Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Create, 0, session)));
        Assert.True(created.Applied, created.Detail);
        var view = created.Data!.Value.Deserialize<PomodoroSessionView>(Json)!;
        Assert.Equal(project.Id, view.Data.ProjectId); // a task implies its project
        Assert.Equal(1, view.Version);
        Assert.Equal(3000, created.Data!.Value.GetProperty("data").GetProperty("focusSeconds").GetInt64());
        Assert.Equal("duplicate_resource", Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Create, 0, session))).ErrorCode);

        // Field rules: end after start, at most 7 days, not in the future, focus + break within the span, round and setting ranges.
        var invalid = await PushAsync(owner,
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { EndedAt = session.StartedAt.AddMinutes(-1) }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { StartedAt = now.AddDays(-8) }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { EndedAt = now.AddMinutes(10) }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { CompletedRounds = 1001 }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { InterruptedRounds = -1 }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { FocusSeconds = 3000, BreakSeconds = 361 }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { FocusMinutes = 0 }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, session with { LongBreakMinutes = 121 }));
        Assert.All(invalid, x => Assert.Equal("validation_error", x.ErrorCode));
        var restInvalid = await owner.PostAsJsonAsync("api/v1/pomodoro/sessions",
            new CreateResource<PomodoroSessionInput>(null, session with { EndedAt = session.StartedAt }), Json);
        Assert.Equal(HttpStatusCode.BadRequest, restInvalid.StatusCode);
        var missingProject = await PushAsync(owner, Mutation(Guid.NewGuid(), MutationOperation.Create, 0,
            session with { ProjectTaskId = null, ProjectId = Guid.NewGuid() }));
        Assert.Equal("not_found", Assert.Single(missingProject).ErrorCode);

        // REST reads what sync wrote, filters on StartedAt, updates are versioned, other accounts cannot see it.
        Assert.Equal(id, (await ReadAsync<PomodoroSessionView>(await owner.GetAsync($"api/v1/pomodoro/sessions/{id}"))).Id);
        var from = Uri.EscapeDataString(now.AddHours(-2).ToString("O"));
        var to = Uri.EscapeDataString(now.ToString("O"));
        Assert.Equal(id, Assert.Single((await ReadAsync<Page<PomodoroSessionView>>(
            await owner.GetAsync($"api/v1/pomodoro/sessions?from={from}&to={to}"))).Items).Id);
        Assert.Empty((await ReadAsync<Page<PomodoroSessionView>>(
            await owner.GetAsync($"api/v1/pomodoro/sessions?to={Uri.EscapeDataString(now.AddHours(-2).ToString("O"))}"))).Items);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"api/v1/pomodoro/sessions/{id}")).StatusCode);
        Assert.Empty((await ReadAsync<Page<PomodoroSessionView>>(await other.GetAsync("api/v1/pomodoro/sessions"))).Items);
        var updated = await owner.PutAsJsonAsync($"api/v1/pomodoro/sessions/{id}",
            new UpdateResource<PomodoroSessionInput>(1, session with { CompletedRounds = 3 }), Json);
        Assert.Equal(3, (await ReadAsync<PomodoroSessionView>(updated)).Data.CompletedRounds);
        Assert.Equal("version_conflict", Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Update, 1, session))).ErrorCode);

        // Deleting and re-creating the same id revives the row with a higher version.
        Assert.True(Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Delete, 2, null))).Applied);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"api/v1/pomodoro/sessions/{id}")).StatusCode);
        var revived = Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Create, 0, session with { InterruptedRounds = 0 })));
        Assert.True(revived.Applied, revived.Detail);
        Assert.Equal(4, revived.Data!.Value.GetProperty("version").GetInt64());

        var feed = await ReadAsync<SyncPage>(await owner.GetAsync($"api/v1/sync/pull?after={start.LatestCursor}&pageSize=250"));
        var changes = feed.Items.Where(x => x.EntityId == id).OrderBy(x => x.Cursor).ToArray();
        Assert.Equal([false, false, true, false], changes.Select(x => x.Deleted));
        Assert.All(changes, x => Assert.Equal("PomodoroSession", x.EntityType));
        Assert.Equal(0, changes[^1].Payload.GetProperty("data").GetProperty("interruptedRounds").GetInt32());

        var deletion = await owner.DeleteAsync($"api/v1/pomodoro/sessions/{id}?version=4");
        Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
        Assert.Empty((await ReadAsync<Page<PomodoroSessionView>>(await owner.GetAsync("api/v1/pomodoro/sessions"))).Items);
    }

    [Fact]
    public async Task AnalyticsReportComputesPerUserAndValidatesTheQuery()
    {
        using var owner = fixture.App.CreateClient();
        using var other = fixture.App.CreateClient();
        await LoginNewAsync(owner, Guid.NewGuid());
        await LoginNewAsync(other, Guid.NewGuid());
        var today = DateOnly.FromDateTime(fixture.Clock.GetUtcNow().UtcDateTime);
        var day = today.AddDays(-3);
        DateTimeOffset At(DateOnly date, int hour, int minute = 0) => new(date.ToDateTime(new TimeOnly(hour, minute)), TimeSpan.Zero);
        // The report is a premium feature.
        Assert.Equal("premium_required", await ErrorCodeAsync(
            await owner.GetAsync($"api/v1/analytics/report?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}&timeZone=UTC"), HttpStatusCode.Forbidden));
        await PostAsync<PremiumStatus>(owner, "billing/dev/premium", new DevPremiumRequest(true));
        await PostAsync<PremiumStatus>(other, "billing/dev/premium", new DevPremiumRequest(true));

        var project = await PostAsync<ProjectView>(owner, "projects", new CreateResource<ProjectInput>(null, new("Analiz")));
        await PostAsync<TimeEntryView>(owner, "time-entries", new CreateResource<TimeEntryInput>(null,
            new(At(day, 9), At(day, 10), new(ProjectId: project.Id, Tags: ["Pomodoro"]))));
        await PostAsync<TimeEntryView>(owner, "time-entries", new CreateResource<TimeEntryInput>(null,
            new(At(day.AddDays(1), 10), At(day.AddDays(1), 10, 30), new())));
        await PostAsync<PomodoroSessionView>(owner, "pomodoro/sessions", new CreateResource<PomodoroSessionInput>(null,
            new(At(day, 9), At(day, 10), 3000, 600, 2, 0, 25, 5, 15, ProjectId: project.Id)));
        await PostAsync<TimeEntryView>(other, "time-entries", new CreateResource<TimeEntryInput>(null,
            new(At(day, 12), At(day, 14), new(Tags: ["pomodoro"]))));
        await PostAsync<PomodoroSessionView>(other, "pomodoro/sessions", new CreateResource<PomodoroSessionInput>(null,
            new(At(day, 12), At(day, 13), 1500, 300, 1, 0, 25, 5, 15)));

        var query = $"api/v1/analytics/report?from={day.AddDays(-1):yyyy-MM-dd}&to={day.AddDays(1):yyyy-MM-dd}&timeZone=UTC";
        var report = await ReadAsync<AnalyticsReport>(await owner.GetAsync(query));
        Assert.Equal(5400, report.Totals.Seconds);
        Assert.Equal(2, report.Totals.Entries);
        Assert.Equal(2, report.Totals.ActiveDays);
        Assert.Equal("day", report.Bucket);
        Assert.Equal([0L, 3600L, 1800L], report.Trend.Select(x => x.Seconds));
        Assert.Equal(1, report.Pomodoro.Sessions);
        Assert.Equal(3600, report.Pomodoro.FocusSeconds);
        Assert.Equal(600, report.Pomodoro.BreakSeconds);
        Assert.Equal(1, report.Pomodoro.CompletionRate);
        Assert.Equal(2, report.Records.TotalEntries);
        Assert.Equal(5400, report.Records.TotalSeconds);
        Assert.Equal(9, report.Hourly.PeakHour);
        Assert.Equal([project.Id, null], report.Projects.Select(x => x.Id));
        Assert.Equal(570, report.Averages.AverageStartMinute); // (09:00 + 10:00) / 2

        var otherReport = await ReadAsync<AnalyticsReport>(await other.GetAsync(query));
        Assert.Equal(7200, otherReport.Totals.Seconds);
        Assert.Equal(1, otherReport.Pomodoro.Sessions);
        Assert.Equal(1, otherReport.Records.TotalEntries);
        var filtered = await ReadAsync<AnalyticsReport>(await owner.GetAsync($"{query}&projectIds={project.Id}&tags=pomodoro&bucket=week&weekStartsOn=0"));
        Assert.Equal(3600, filtered.Totals.Seconds);
        Assert.Equal("week", filtered.Bucket);
        Assert.Equal(0, filtered.WeekStartsOn);
        Assert.Equal(1, filtered.Pomodoro.Sessions);

        // The wire format uses camelCase names and yyyy-MM-dd dates inside the usual envelope.
        using (var response = await owner.GetAsync(query))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var data = document.RootElement.GetProperty("data");
            Assert.True(document.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(day.AddDays(-1).ToString("yyyy-MM-dd"), data.GetProperty("from").GetString());
            Assert.Equal(7, data.GetProperty("hourly").GetProperty("matrix").GetArrayLength());
            Assert.Equal(24, data.GetProperty("pomodoro").GetProperty("byHour").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("totals").GetProperty("change").ValueKind);
            Assert.Equal(day.ToString("yyyy-MM-dd"), data.GetProperty("records").GetProperty("bestDay").GetProperty("date").GetString());
        }

        foreach (var invalid in new[]
        {
            $"api/v1/analytics/report?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}&timeZone=Mars%2FOlympus",
            $"api/v1/analytics/report?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}",
            $"api/v1/analytics/report?from={day:yyyy-MM-dd}&to={day.AddDays(-1):yyyy-MM-dd}&timeZone=UTC",
            $"api/v1/analytics/report?from={day.AddDays(-1100):yyyy-MM-dd}&to={day:yyyy-MM-dd}&timeZone=UTC",
            $"api/v1/analytics/report?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}&timeZone=UTC&bucket=year",
            $"api/v1/analytics/report?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}&timeZone=UTC&weekStartsOn=7",
            $"api/v1/analytics/report?from=not-a-date&to={day:yyyy-MM-dd}&timeZone=UTC",
        })
        {
            using var response = await owner.GetAsync(invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("validation_error", await response.Content.ReadAsStringAsync());
        }
        using var anonymous = fixture.App.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(query)).StatusCode);
    }

    [Fact]
    public async Task DayTemplatesSyncValidateAndStayPrivate()
    {
        using var owner = fixture.App.CreateClient();
        using var other = fixture.App.CreateClient();
        var device = Guid.NewGuid();
        await LoginNewAsync(owner, device);
        await LoginNewAsync(other, Guid.NewGuid());
        var start = await ReadAsync<SyncStatus>(await owner.GetAsync("api/v1/sync/status"));
        SyncMutation Mutation(Guid id, MutationOperation operation, long version, object? payload) =>
            new(Guid.NewGuid(), "DayTemplate", id, operation, version,
                payload is null ? null : JsonSerializer.SerializeToElement(payload, Json), null, device);

        var id = Guid.NewGuid();
        var template = new DayTemplateInput("  İş günü ", [
            new("Kitap", 22 * 60, 30, Notes: "  "),
            new("Spor", 7 * 60, 60, Color: "green"),
        ]);
        var created = Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Create, 0, template)));
        Assert.True(created.Applied, created.Detail);
        var view = created.Data!.Value.Deserialize<DayTemplateView>(Json)!;
        Assert.Equal("İş günü", view.Data.Name);
        Assert.Equal(["Spor", "Kitap"], view.Data.Blocks.Select(x => x.Title));
        Assert.Null(view.Data.Blocks[1].Notes);

        var invalid = await PushAsync(owner,
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, template with { Name = " " }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, template with { Blocks = [] }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, template with { Blocks = [new("Late", 1440, 30)] }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, template with { Blocks = [.. Enumerable.Repeat(new DayTemplateBlockInput("x", 0, 5), 51)] }));
        Assert.All(invalid, x => Assert.Equal("validation_error", x.ErrorCode));
        var missingProject = await PushAsync(owner, Mutation(Guid.NewGuid(), MutationOperation.Create, 0,
            template with { Blocks = [new("Proje", 600, 60, ProjectId: Guid.NewGuid())] }));
        Assert.Equal("not_found", Assert.Single(missingProject).ErrorCode);

        // REST reads what sync wrote; updates are versioned; other accounts cannot see it.
        var list = await ReadAsync<Page<DayTemplateView>>(await owner.GetAsync("api/v1/planner/templates"));
        Assert.Equal(id, Assert.Single(list.Items).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"api/v1/planner/templates/{id}")).StatusCode);
        var renamed = await owner.PutAsJsonAsync($"api/v1/planner/templates/{id}",
            new UpdateResource<DayTemplateInput>(1, template with { Name = "Hafta içi" }), Json);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var stale = await PushAsync(owner, Mutation(id, MutationOperation.Update, 1, template));
        Assert.Equal("version_conflict", Assert.Single(stale).ErrorCode);

        Assert.True(Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Delete, 2, null))).Applied);
        var feed = await ReadAsync<SyncPage>(await owner.GetAsync($"api/v1/sync/pull?after={start.LatestCursor}&pageSize=250"));
        Assert.Equal([false, false, true], feed.Items.Where(x => x.EntityId == id).OrderBy(x => x.Cursor).Select(x => x.Deleted));
        Assert.All(feed.Items.Where(x => x.EntityId == id), x => Assert.Equal("DayTemplate", x.EntityType));
        Assert.Empty((await ReadAsync<Page<DayTemplateView>>(await owner.GetAsync("api/v1/planner/templates"))).Items);
    }

    [Fact]
    public async Task SyncPushValidatesPayloadsWithTheRestRules()
    {
        using var client = fixture.CreateClient(NextAddress());
        var device = Guid.NewGuid();
        await LoginNewAsync(client, device);
        var profile = await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"));
        SyncMutation Create(string type, object payload) => new(Guid.NewGuid(), type, Guid.NewGuid(), MutationOperation.Create, 0,
            JsonSerializer.SerializeToElement(payload, Json), null, device);
        var now = fixture.Clock.GetUtcNow();

        // Invalid mutations fail one by one with validation_error; the valid one in the same batch is still applied.
        var results = await PushAsync(client,
            Create("Category", new CategoryInput(new string('x', 121))),
            Create("Category", new { name = (string?)null }),
            Create("Category", new { description = "no name" }),
            Create("Category", new CategoryInput("Icon", Icon: new string('x', 81))),
            Create("Project", new ProjectInput("Project", EstimatedDurationSeconds: -1)),
            Create("ProjectTask", new { title = (string?)null, projectId = Guid.NewGuid() }),
            Create("TimeEntry", new { startedAt = now.AddHours(-1), endedAt = now, activity = (object?)null }),
            Create("TimeEntry", new TimeEntryInput(now.AddHours(-1), now, new ActivityInput(Description: new string('x', 4001)))),
            Create("Category", new CategoryInput("Valid")));
        Assert.Equal(9, results.Length);
        Assert.All(results[..^1], x =>
        {
            Assert.False(x.Applied);
            Assert.Equal("validation_error", x.ErrorCode);
        });
        Assert.True(results[^1].Applied, results[^1].Detail);
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.Categories.CountAsync(x => x.UserId == profile.Id));
            Assert.Equal(0, await db.Projects.CountAsync(x => x.UserId == profile.Id));
            Assert.Equal(1, await db.MutationReceipts.CountAsync(x => x.UserId == profile.Id));
        }

        // REST applies the same attribute rules through MVC model validation.
        var longName = await client.PostAsJsonAsync("api/v1/categories",
            new CreateResource<CategoryInput>(null, new(new string('x', 121))), Json);
        Assert.Equal(HttpStatusCode.BadRequest, longName.StatusCode);
        var negative = await client.PostAsJsonAsync("api/v1/projects",
            new CreateResource<ProjectInput>(null, new("Project", EstimatedDurationSeconds: -1)), Json);
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("api/v1/categories?pageNumber=10001")).StatusCode);
    }

    [Fact]
    public async Task RefreshRetryWithinTheGraceWindowKeepsTheSession()
    {
        using var client = fixture.CreateClient(NextAddress());
        var original = await LoginNewAsync(client, Guid.NewGuid());
        var lost = await PostAsync<TokenPair>(client, "auth/refresh", new TokenRequest(original.RefreshToken));
        var retry = await PostAsync<TokenPair>(client, "auth/refresh", new TokenRequest(original.RefreshToken));
        Assert.NotEqual(lost.RefreshToken, retry.RefreshToken);
        Assert.Equal(original.SessionId, retry.SessionId);

        // The pair from the lost response is gone; the retried pair keeps working.
        var stale = await client.PostAsJsonAsync("api/v1/auth/refresh", new TokenRequest(lost.RefreshToken), Json);
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        var next = await PostAsync<TokenPair>(client, "auth/refresh", new TokenRequest(retry.RefreshToken));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", next.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/v1/users/me")).StatusCode);
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Null((await db.Sessions.SingleAsync(x => x.Id == original.SessionId)).RevokedAt);
            Assert.Equal(1, await db.RefreshTokens.CountAsync(x => x.SessionId == original.SessionId && x.RedeemedAt == null));
        }

        // Once a newer token has been redeemed, the old one is no longer a retry: reuse revokes the session.
        var replay = await client.PostAsJsonAsync("api/v1/auth/refresh", new TokenRequest(original.RefreshToken), Json);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("api/v1/users/me")).StatusCode);
    }

    [Fact]
    public async Task AccountLimitsHoldAcrossClientAddresses()
    {
        var email = NewEmail();
        using (var client = fixture.CreateClient(NextAddress()))
            Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("api/v1/auth/register",
                new RegisterRequest(email, Password, "tracker", "Tracker"), Json)).StatusCode);

        async Task<HttpResponseMessage> Login(string address, string password)
        {
            using var client = fixture.CreateClient(NextAddress());
            return await client.PostAsJsonAsync("api/v1/auth/login", new LoginRequest(address, password, Guid.NewGuid(), "Phone"), Json);
        }

        // Every attempt comes from a new IP, so only the per-account counter can stop it. Unknown addresses behave the same.
        var unknown = NewEmail();
        foreach (var address in new[] { email, unknown })
        {
            for (var i = 0; i < AccountThrottle.MaxFailedLogins; i++)
                Assert.Equal(HttpStatusCode.Unauthorized, (await Login(address, "wrong-password-123")).StatusCode);
            var locked = await Login(address, Password);
            Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
            Assert.Contains("rate_limited", await locked.Content.ReadAsStringAsync());
        }

        fixture.Clock.Advance((long)AccountThrottle.Lockout.TotalSeconds + 1);
        Assert.Equal(HttpStatusCode.OK, (await Login(email, Password)).StatusCode);

        for (var i = 0; i < AccountThrottle.MaxRequests; i++)
        {
            using var client = fixture.CreateClient(NextAddress());
            Assert.Equal(HttpStatusCode.Accepted,
                (await client.PostAsJsonAsync("api/v1/auth/forgot-password", new EmailRequest(unknown), Json)).StatusCode);
        }
        using var last = fixture.CreateClient(NextAddress());
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await last.PostAsJsonAsync("api/v1/auth/forgot-password", new EmailRequest(unknown), Json)).StatusCode);
    }

    [Fact]
    public async Task AccountEmailsAreQueuedWithHttpsFragmentLinks()
    {
        using var client = fixture.CreateClient(NextAddress());
        var email = NewEmail();
        await LoginNewAsync(client, Guid.NewGuid(), email);
        var verify = await fixture.Mail.NextAsync(email);
        Assert.Equal(AccountTokenPurpose.VerifyEmail, verify.Purpose);
        Assert.Matches("^https://links\\.example\\.com/verify-email#token=[A-Za-z0-9_-]{43}$", verify.Body);
        var token = verify.Body[(verify.Body.IndexOf("#token=", StringComparison.Ordinal) + 7)..];
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync("api/v1/auth/verify-email", new TokenRequest(token), Json)).StatusCode);
        Assert.True((await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"))).EmailVerified);

        // The dispatcher sends in order, so once the second message arrives nothing is pending for the unknown address.
        var unknown = NewEmail();
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.PostAsJsonAsync("api/v1/auth/forgot-password", new EmailRequest(unknown), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.PostAsJsonAsync("api/v1/auth/forgot-password", new EmailRequest(email), Json)).StatusCode);
        var reset = await fixture.Mail.NextAsync(email);
        Assert.Equal(AccountTokenPurpose.ResetPassword, reset.Purpose);
        Assert.StartsWith("https://links.example.com/reset-password#token=", reset.Body);
        Assert.True(fixture.Mail.IsEmpty(unknown));

        // Mail goes through the outbox table; once sent, the stored link (a raw token) is cleared.
        await EventuallyAsync(async () => (await OutboxAsync(email)).All(x => x.SentAt != null));
        var rows = await OutboxAsync(email);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, x => Assert.Null(x.Body));
        Assert.Empty(await OutboxAsync(unknown));
    }

    [Fact]
    public async Task OutboxRetriesFailedDeliveryAndDropsExpiredMail()
    {
        var email = NewEmail();
        fixture.Mail.FailNext(email, 1);
        using (var client = fixture.CreateClient(NextAddress()))
            Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("api/v1/auth/register",
                new RegisterRequest(email, Password, "tracker", "Tracker"), Json)).StatusCode);

        // The first attempt fails: the row keeps its link and is scheduled for a backed-off retry.
        await EventuallyAsync(async () => (await OutboxAsync(email)).SingleOrDefault()?.LastError is not null);
        var failed = Assert.Single(await OutboxAsync(email));
        Assert.Equal(1, failed.Attempts);
        Assert.NotNull(failed.Body);
        Assert.Null(failed.SentAt);
        Assert.True(failed.NextAttemptAt > fixture.Clock.GetUtcNow());
        Assert.True(fixture.Mail.IsEmpty(email));

        fixture.Clock.Advance((long)EmailDispatcher.Backoff(1).TotalSeconds + 1);
        fixture.App.Services.GetRequiredService<EmailOutboxSignal>().Notify();
        var mail = await fixture.Mail.NextAsync(email);
        Assert.Equal(AccountTokenPurpose.VerifyEmail, mail.Purpose);
        Assert.StartsWith("https://links.example.com/verify-email#token=", mail.Body);
        await EventuallyAsync(async () => (await OutboxAsync(email)).Single().SentAt is not null);
        var sent = Assert.Single(await OutboxAsync(email));
        Assert.Equal(2, sent.Attempts);
        Assert.Null(sent.Body);
        Assert.Null(sent.LastError);

        // A row whose token has expired is dropped (link cleared) instead of sent; due rows are sent exactly once even when
        // several dispatchers (instances) claim concurrently.
        var now = fixture.Clock.GetUtcNow();
        var stale = NewEmail();
        var bulk = NewEmail();
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.EmailOutbox.Add(new EmailOutboxMessage
            {
                Recipient = stale, Purpose = AccountTokenPurpose.ResetPassword, Body = "https://links.example.com/reset-password#token=x",
                CreatedAt = now.AddMinutes(-31), NextAttemptAt = now.AddMinutes(-31), ExpiresAt = now.AddMinutes(-1)
            });
            db.EmailOutbox.AddRange(Enumerable.Range(0, 30).Select(i => new EmailOutboxMessage
            {
                Recipient = bulk, Purpose = AccountTokenPurpose.ResetPassword, Body = $"https://links.example.com/reset-password#token={i}",
                CreatedAt = now, NextAttemptAt = now, ExpiresAt = now.AddMinutes(30)
            }));
            await db.SaveChangesAsync();
        }
        var dispatcher = fixture.App.Services.GetRequiredService<EmailDispatcher>();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => dispatcher.DispatchAsync(CancellationToken.None)));
        await dispatcher.DispatchAsync(CancellationToken.None);
        await EventuallyAsync(async () => (await OutboxAsync(bulk)).All(x => x.SentAt != null));
        Assert.Equal(30, fixture.Mail.Count(bulk));
        Assert.All(await OutboxAsync(bulk), x => Assert.Equal(1, x.Attempts));
        var dropped = Assert.Single(await OutboxAsync(stale));
        Assert.NotNull(dropped.FailedAt);
        Assert.Null(dropped.Body);
        Assert.Null(dropped.SentAt);
        Assert.True(fixture.Mail.IsEmpty(stale));
    }

    [Fact]
    public async Task AccountThrottleStateIsSharedThroughPostgres()
    {
        var clock = new ManualClock(fixture.Clock.GetUtcNow());
        var scopes = fixture.App.Services.GetRequiredService<IServiceScopeFactory>();
        // Two throttles over the same database behave like two API instances (or one instance before and after a restart).
        var first = new AccountThrottle(scopes, clock);
        var second = new AccountThrottle(scopes, clock);
        var a = NewEmail().ToUpperInvariant();
        var b = NewEmail().ToUpperInvariant();
        var ct = CancellationToken.None;

        for (var i = 0; i < AccountThrottle.MaxFailedLogins; i++)
        {
            await first.AcquireAsync(AccountAction.Login, a, ct);
            await first.LoginFailedAsync(a, ct);
        }
        Assert.Equal(429, (await Assert.ThrowsAsync<ApiException>(() => second.AcquireAsync(AccountAction.Login, a, ct))).Status);
        await second.AcquireAsync(AccountAction.Login, b, ct);
        clock.Now += AccountThrottle.Lockout;
        await second.AcquireAsync(AccountAction.Login, a, ct);

        for (var i = 0; i < AccountThrottle.MaxFailedLogins - 1; i++)
            await second.LoginFailedAsync(a, ct);
        await first.LoginSucceededAsync(a, ct);
        await second.LoginFailedAsync(a, ct);
        await first.AcquireAsync(AccountAction.Login, a, ct);

        // Concurrent requests for a new address: the UPSERT is atomic, so exactly the limit gets through.
        var c = NewEmail().ToUpperInvariant();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, AccountThrottle.MaxRequests * 2).Select(async i =>
        {
            try
            {
                await (i % 2 == 0 ? first : second).AcquireAsync(AccountAction.ResetPassword, c, ct);
                return true;
            }
            catch (ApiException ex) when (ex.Status == 429)
            {
                return false;
            }
        }));
        Assert.Equal(AccountThrottle.MaxRequests, outcomes.Count(x => x));
        await first.AcquireAsync(AccountAction.VerifyEmail, c, ct);
        clock.Now += AccountThrottle.Window;
        await second.AcquireAsync(AccountAction.ResetPassword, c, ct);

        // Rows are keyed by a hash of the address, never the address itself.
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var keys = new[] { AccountThrottle.KeyHash(a), AccountThrottle.KeyHash(c) };
        Assert.Equal(3, await db.AccountThrottles.CountAsync(x => keys.Contains(x.KeyHash)));
        Assert.False(await db.AccountThrottles.AnyAsync(x => x.KeyHash.Contains("@")));
    }

    [Fact]
    public async Task MaintenanceRemovesDeadSessionsTokensThrottlesAndOldOutboxRows()
    {
        using var client = fixture.CreateClient(NextAddress());
        var live = await LoginNewAsync(client, Guid.NewGuid());
        var profile = await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"));
        var now = fixture.Clock.GetUtcNow();
        var old = now - MaintenanceService.SessionRetention - TimeSpan.FromHours(1);
        Session NewSession(DateTimeOffset expiresAt, DateTimeOffset? revokedAt) => new()
        {
            UserId = profile.Id, DeviceId = Guid.NewGuid(), DeviceName = "Old", CreatedAt = old.AddDays(-30),
            ExpiresAt = expiresAt, RevokedAt = revokedAt
        };
        var revokedLongAgo = NewSession(now.AddDays(20), old);
        var expiredLongAgo = NewSession(old, null);
        var revokedRecently = NewSession(now.AddDays(20), now.AddDays(-1));
        AccountToken NewToken(DateTimeOffset expiresAt, DateTimeOffset? redeemedAt) => new()
        {
            UserId = profile.Id, Hash = TokenIssuer.Hash(TokenIssuer.NewSecret()), Purpose = AccountTokenPurpose.ResetPassword,
            ExpiresAt = expiresAt, RedeemedAt = redeemedAt
        };
        var redeemed = NewToken(now.AddMinutes(10), now.AddDays(-2));
        var expired = NewToken(now.AddDays(-2), null);
        var pending = NewToken(now.AddMinutes(10), null);
        var deadThrottle = new AccountThrottleEntry { Scope = 1, KeyHash = TokenIssuer.Hash(NewEmail()), WindowStart = now.AddMinutes(-20), ExpiresAt = now.AddMinutes(-5) };
        var liveThrottle = new AccountThrottleEntry { Scope = 1, KeyHash = TokenIssuer.Hash(NewEmail()), WindowStart = now, ExpiresAt = now.AddMinutes(15) };
        EmailOutboxMessage NewMail(DateTimeOffset createdAt) => new()
        {
            Recipient = NewEmail(), Purpose = AccountTokenPurpose.VerifyEmail, CreatedAt = createdAt, NextAttemptAt = createdAt,
            ExpiresAt = createdAt.AddHours(24), SentAt = createdAt
        };
        var oldMail = NewMail(now - EmailDispatcher.Retention - TimeSpan.FromHours(1));
        var recentMail = NewMail(now.AddDays(-1));
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Sessions.AddRange(revokedLongAgo, expiredLongAgo, revokedRecently);
            db.RefreshTokens.Add(new RefreshToken { SessionId = revokedLongAgo.Id, Hash = TokenIssuer.Hash(TokenIssuer.NewSecret()) });
            db.AccountTokens.AddRange(redeemed, expired, pending);
            db.AccountThrottles.AddRange(deadThrottle, liveThrottle);
            db.EmailOutbox.AddRange(oldMail, recentMail);
            await db.SaveChangesAsync();
        }

        var result = await fixture.App.Services.GetRequiredService<MaintenanceService>().RunAsync(CancellationToken.None);
        Assert.True(result.Sessions >= 2 && result.AccountTokens >= 2 && result.Throttles >= 1 && result.EmailOutbox >= 1, result.ToString());
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sessions = await db.Sessions.Where(x => x.UserId == profile.Id).Select(x => x.Id).ToListAsync();
            Assert.Equal(new[] { live.SessionId, revokedRecently.Id }.Order(), sessions.Order());
            Assert.False(await db.RefreshTokens.AnyAsync(x => x.SessionId == revokedLongAgo.Id));
            Assert.True(await db.RefreshTokens.AnyAsync(x => x.SessionId == live.SessionId));
            Assert.Equal(new[] { pending.Id }, await db.AccountTokens.Where(x => x.UserId == profile.Id && x.Purpose == AccountTokenPurpose.ResetPassword).Select(x => x.Id).ToListAsync());
            Assert.False(await db.AccountThrottles.AnyAsync(x => x.KeyHash == deadThrottle.KeyHash));
            Assert.True(await db.AccountThrottles.AnyAsync(x => x.KeyHash == liveThrottle.KeyHash));
            Assert.False(await db.EmailOutbox.AnyAsync(x => x.Id == oldMail.Id));
            Assert.True(await db.EmailOutbox.AnyAsync(x => x.Id == recentMail.Id));
        }

        // The live session keeps working, including refresh.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/v1/users/me")).StatusCode);
        await PostAsync<TokenPair>(client, "auth/refresh", new TokenRequest(live.RefreshToken));
    }

    [Fact]
    public async Task SyncCompactionKeepsPullsConvergentFromAnyCursor()
    {
        using var client = fixture.CreateClient(NextAddress());
        var device = Guid.NewGuid();
        await LoginNewAsync(client, device);
        var profile = await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"));
        SyncMutation Change(Guid id, MutationOperation operation, long version, string? name) => new(Guid.NewGuid(), "Category",
            id, operation, version, name is null ? null : JsonSerializer.SerializeToElement(new CategoryInput(name), Json), null, device);
        async Task Push(params SyncMutation[] mutations) =>
            Assert.All(await PushAsync(client, mutations), x => Assert.True(x.Applied, x.Detail));
        async Task<List<SyncItem>> PullAll(long after)
        {
            var items = new List<SyncItem>();
            for (;;)
            {
                var page = await ReadAsync<SyncPage>(await client.GetAsync($"api/v1/sync/pull?after={after}&pageSize=2"));
                items.AddRange(page.Items);
                after = page.NextCursor;
                if (!page.HasMore)
                    return items;
            }
        }

        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        await Push(Change(a, MutationOperation.Create, 0, "A1"), Change(a, MutationOperation.Update, 1, "A2"),
            Change(b, MutationOperation.Create, 0, "B1"), Change(a, MutationOperation.Update, 2, "A3"),
            Change(b, MutationOperation.Delete, 1, null), Change(c, MutationOperation.Create, 0, "C1"));
        // Everything so far is older than the compaction age; one more change of C stays recent.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var past = fixture.Clock.GetUtcNow() - MaintenanceService.SyncCompactionAge - TimeSpan.FromDays(10);
            await db.SyncChanges.Where(x => x.UserId == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.CreatedAt, past));
        }
        await Push(Change(c, MutationOperation.Update, 1, "C2"));

        var before = await PullAll(0);
        Assert.Equal(7, before.Count);
        var expected = Apply(new(), before);
        // Clients that stopped after A's first change and after B's creation, both rows that compaction removes.
        var cursors = new[] { before.First(x => x.EntityId == a).Cursor, before.First(x => x.EntityId == b).Cursor };
        var partial = cursors.Select(cursor => Apply(new(), before.Where(x => x.Cursor <= cursor))).ToArray();

        var result = await fixture.App.Services.GetRequiredService<MaintenanceService>().RunAsync(CancellationToken.None);
        Assert.True(result.SyncChanges >= 4, result.ToString());
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var remaining = await db.SyncChanges.Where(x => x.UserId == profile.Id).OrderBy(x => x.Cursor).ToListAsync();
            Assert.Equal(new[] { (a, 3L, false), (b, 2L, true), (c, 2L, false) },
                remaining.Select(x => (x.EntityId, x.Version, x.Deleted)).OrderBy(x => x.EntityId == a ? 0 : x.EntityId == b ? 1 : 2));
            Assert.DoesNotContain(remaining, x => cursors.Contains(x.Cursor));
        }

        // Bootstrap and pulls from compacted cursors reach the same state; B still arrives as a delete.
        var after = await PullAll(0);
        Assert.Equal(expected, Apply(new(), after));
        Assert.Contains(after, x => x.EntityId == b && x.Deleted);
        for (var i = 0; i < cursors.Length; i++)
        {
            var delta = await PullAll(cursors[i]);
            Assert.Equal(expected, Apply(partial[i], delta));
            Assert.Contains(delta, x => x.EntityId == b && x.Deleted);
        }

        // Cursors beyond the user's feed still require a bootstrap.
        var latest = (await ReadAsync<SyncStatus>(await client.GetAsync("api/v1/sync/status"))).LatestCursor;
        Assert.Equal(before.Max(x => x.Cursor), latest);
        Assert.Empty(await PullAll(latest));
        var beyond = await client.GetAsync($"api/v1/sync/pull?after={latest + 1000}");
        Assert.Equal(HttpStatusCode.Conflict, beyond.StatusCode);
        Assert.Contains("invalid_cursor", await beyond.Content.ReadAsStringAsync());
    }

    // Applies pulled items the way the mobile client does: older versions are ignored and deletes remove the entity.
    private static SortedDictionary<Guid, (long Version, string Payload)> Apply(
        SortedDictionary<Guid, (long Version, string Payload)> state, IEnumerable<SyncItem> items)
    {
        var result = new SortedDictionary<Guid, (long Version, string Payload)>(state);
        var versions = new Dictionary<Guid, long>(state.Select(x => KeyValuePair.Create(x.Key, x.Value.Version)));
        foreach (var item in items)
        {
            if (versions.TryGetValue(item.EntityId, out var known) && item.Version < known)
                continue;
            versions[item.EntityId] = item.Version;
            if (item.Deleted)
                result.Remove(item.EntityId);
            else
                result[item.EntityId] = (item.Version, item.Payload.GetRawText());
        }
        return result;
    }

    private async Task<List<EmailOutboxMessage>> OutboxAsync(string recipient)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().EmailOutbox.AsNoTracking()
            .Where(x => x.Recipient == recipient).OrderBy(x => x.CreatedAt).ToListAsync();
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition was not met within 10 seconds.");
            await Task.Delay(50);
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task QuotasRejectCreatesThroughRestAndSync()
    {
        using var client = fixture.CreateClient(NextAddress());
        var device = Guid.NewGuid();
        await LoginNewAsync(client, device);
        var profile = await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"));
        var now = fixture.Clock.GetUtcNow();
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Categories.AddRange(Enumerable.Range(0, UserQuotas.Categories).Select(i => new Category
            {
                Id = Guid.NewGuid(), UserId = profile.Id, Name = $"Category {i}", Version = 1, CreatedAt = now, UpdatedAt = now
            }));
            await db.SaveChangesAsync();
        }

        var rest = await client.PostAsJsonAsync("api/v1/categories", new CreateResource<CategoryInput>(null, new("One more")), Json);
        Assert.Equal(HttpStatusCode.BadRequest, rest.StatusCode);
        Assert.Contains("quota_exceeded", await rest.Content.ReadAsStringAsync());
        var sync = Assert.Single(await PushAsync(client, new SyncMutation(Guid.NewGuid(), "Category", Guid.NewGuid(),
            MutationOperation.Create, 0, JsonSerializer.SerializeToElement(new CategoryInput("One more"), Json), null, device)));
        Assert.Equal("quota_exceeded", sync.ErrorCode);
        // Projects have their own budget.
        await PostAsync<ProjectView>(client, "projects", new CreateResource<ProjectInput>(null, new("Project")));

        // Goals: at most 100 per account.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Goals.AddRange(Enumerable.Range(0, UserQuotas.Goals).Select(i => new Goal
            {
                Id = Guid.NewGuid(), UserId = profile.Id, Title = $"Goal {i}", Period = GoalPeriod.Daily, TargetMinutes = 30,
                Version = 1, CreatedAt = now, UpdatedAt = now
            }));
            await db.SaveChangesAsync();
        }
        Assert.Equal("quota_exceeded", await ErrorCodeAsync(await client.PostAsJsonAsync("api/v1/goals",
            new CreateResource<GoalInput>(null, new("One more", GoalPeriod.Weekly, 60)), Json), HttpStatusCode.BadRequest));
        var goalSync = Assert.Single(await PushAsync(client, new SyncMutation(Guid.NewGuid(), "Goal", Guid.NewGuid(),
            MutationOperation.Create, 0, JsonSerializer.SerializeToElement(new GoalInput("One more", GoalPeriod.Daily, 60), Json), null, device)));
        Assert.Equal("quota_exceeded", goalSync.ErrorCode);
    }

    [Fact]
    public async Task SecurityHeadersAppLinksAndReceiptRetention()
    {
        using var client = fixture.CreateClient(NextAddress());
        var live = await client.GetAsync("/health/live");
        Assert.Equal("nosniff", Assert.Single(live.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(live.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(live.Headers.GetValues("Referrer-Policy")));
        var login = await client.PostAsJsonAsync("api/v1/auth/login", new LoginRequest(NewEmail(), Password, Guid.NewGuid(), "Phone"), Json);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.True(login.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(login.Headers.GetValues("X-Content-Type-Options")));

        var apple = await client.GetAsync("/.well-known/apple-app-site-association");
        Assert.Equal(HttpStatusCode.OK, apple.StatusCode);
        Assert.Equal("application/json", apple.Content.Headers.ContentType?.MediaType);
        using (var document = JsonDocument.Parse(await apple.Content.ReadAsStringAsync()))
        {
            var details = document.RootElement.GetProperty("applinks").GetProperty("details")[0];
            Assert.Equal("ABCDE12345.com.example.lifetracker", details.GetProperty("appIDs")[0].GetString());
            Assert.Equal(["/verify-email", "/reset-password"],
                details.GetProperty("components").EnumerateArray().Select(x => x.GetProperty("/").GetString()));
        }
        var android = await client.GetAsync("/.well-known/assetlinks.json");
        Assert.Equal(HttpStatusCode.OK, android.StatusCode);
        using (var document = JsonDocument.Parse(await android.Content.ReadAsStringAsync()))
        {
            var target = document.RootElement[0].GetProperty("target");
            Assert.Equal("com.example.lifetracker", target.GetProperty("package_name").GetString());
            Assert.Equal("AA:BB:CC", target.GetProperty("sha256_cert_fingerprints")[0].GetString());
        }

        await LoginNewAsync(client, Guid.NewGuid());
        var profile = await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"));
        var now = fixture.Clock.GetUtcNow();
        MutationReceipt Receipt(DateTimeOffset createdAt) => new()
        {
            UserId = profile.Id, DeviceId = Guid.NewGuid(), MutationId = Guid.NewGuid(), Fingerprint = "test", Result = "{}",
            CreatedAt = createdAt
        };
        var old = Receipt(now - MaintenanceService.ReceiptRetention - TimeSpan.FromDays(1));
        var recent = Receipt(now - TimeSpan.FromDays(1));
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.MutationReceipts.AddRange(old, recent);
        await db.SaveChangesAsync();
        Assert.True((await fixture.App.Services.GetRequiredService<MaintenanceService>().RunAsync(CancellationToken.None)).Receipts >= 1);
        Assert.False(await db.MutationReceipts.AnyAsync(x => x.MutationId == old.MutationId));
        Assert.True(await db.MutationReceipts.AnyAsync(x => x.MutationId == recent.MutationId));
    }

    [Fact]
    public async Task TimeEntryDurationsSupportSplitAndMergeThroughRestAndSync()
    {
        using var client = fixture.CreateClient(NextAddress());
        var device = Guid.NewGuid();
        await LoginNewAsync(client, device);
        var now = fixture.Clock.GetUtcNow();

        // Manual entries: an explicit duration must fit inside the interval; omitted keeps the whole span.
        var merged = await PostAsync<TimeEntryView>(client, "time-entries", new CreateResource<TimeEntryInput>(null,
            new(now.AddMinutes(-60), now.AddMinutes(-30), new(), 600)));
        Assert.Equal(600, merged.DurationSeconds);
        Assert.Equal(TimeEntrySource.Manual, merged.Source);
        var plain = await PostAsync<TimeEntryView>(client, "time-entries", new CreateResource<TimeEntryInput>(null,
            new(now.AddMinutes(-20), now.AddMinutes(-10), new())));
        Assert.Equal(600, plain.DurationSeconds);
        var longer = await client.PostAsJsonAsync("api/v1/time-entries", new CreateResource<TimeEntryInput>(null,
            new(now.AddMinutes(-20), now.AddMinutes(-10), new(), 601)), Json);
        Assert.Equal("validation_error", await ErrorCodeAsync(longer, HttpStatusCode.BadRequest));
        var zero = await client.PutAsJsonAsync($"api/v1/time-entries/{merged.Id}", new UpdateResource<TimeEntryInput>(
            merged.Version, new(merged.StartedAt, merged.EndedAt, new(), 0)), Json);
        Assert.Equal("validation_error", await ErrorCodeAsync(zero, HttpStatusCode.BadRequest));
        var shortened = await ReadAsync<TimeEntryView>(await client.PutAsJsonAsync($"api/v1/time-entries/{merged.Id}",
            new UpdateResource<TimeEntryInput>(merged.Version, new(merged.StartedAt, merged.EndedAt, new(), 900)), Json));
        Assert.Equal(900, shortened.DurationSeconds);

        // A timer entry spanning 120 s with 90 s tracked (30 s paused).
        async Task<TimeEntryView> TimerEntryAsync()
        {
            var timer = await PostAsync<TimerView>(client, "timer/start", new TimerStart(Guid.NewGuid(), Guid.NewGuid(), new()));
            fixture.Clock.Advance(60);
            var paused = await PostAsync<TimerView>(client, "timer/pause", new TimerCommand(timer.Id, Guid.NewGuid(), timer.Version));
            fixture.Clock.Advance(30);
            var resumed = await PostAsync<TimerView>(client, "timer/resume", new TimerCommand(timer.Id, Guid.NewGuid(), paused.Version));
            fixture.Clock.Advance(30);
            var stopped = await PostAsync<TimerView>(client, "timer/stop", new TimerCommand(timer.Id, Guid.NewGuid(), resumed.Version));
            var entry = await ReadAsync<TimeEntryView>(await client.GetAsync($"api/v1/time-entries/{stopped.TimeEntryId}"));
            Assert.Equal(90, entry.DurationSeconds);
            Assert.Equal(120, (entry.EndedAt - entry.StartedAt).TotalSeconds);
            return entry;
        }
        Task<HttpResponseMessage> Put(TimeEntryView entry, DateTimeOffset start, DateTimeOffset end, long? duration) =>
            client.PutAsJsonAsync($"api/v1/time-entries/{entry.Id}",
                new UpdateResource<TimeEntryInput>(entry.Version, new(start, end, entry.Activity, duration)), Json);

        var timed = await TimerEntryAsync();
        var extended = await Put(timed, timed.StartedAt.AddSeconds(-1), timed.EndedAt, null);
        Assert.Equal("validation_error", await ErrorCodeAsync(extended, HttpStatusCode.BadRequest));
        var later = await Put(timed, timed.StartedAt.AddSeconds(10), timed.EndedAt.AddSeconds(1), null);
        Assert.Equal("validation_error", await ErrorCodeAsync(later, HttpStatusCode.BadRequest));
        var grown = await Put(timed, timed.StartedAt, timed.EndedAt, 91);
        Assert.Equal("validation_error", await ErrorCodeAsync(grown, HttpStatusCode.BadRequest));
        var relabelled = await ReadAsync<TimeEntryView>(await Put(timed, timed.StartedAt, timed.EndedAt, 90));
        Assert.Equal(90, relabelled.DurationSeconds);

        // Narrowing to the first 60 s keeps 90 * 60 / 120 = 45 s by default.
        var half = await ReadAsync<TimeEntryView>(await Put(relabelled, relabelled.StartedAt, relabelled.StartedAt.AddSeconds(60), null));
        Assert.Equal(45, half.DurationSeconds);
        Assert.Equal(TimeEntrySource.Timer, half.Source);
        var beyond = await Put(half, half.StartedAt, half.StartedAt.AddSeconds(50), 46);
        Assert.Equal("validation_error", await ErrorCodeAsync(beyond, HttpStatusCode.BadRequest));
        var reextended = await Put(half, half.StartedAt, half.StartedAt.AddSeconds(61), null);
        Assert.Equal("validation_error", await ErrorCodeAsync(reextended, HttpStatusCode.BadRequest));
        var explicitPart = await ReadAsync<TimeEntryView>(await Put(half, half.StartedAt, half.StartedAt.AddSeconds(40), 40));
        Assert.Equal(40, explicitPart.DurationSeconds);

        // The same rules through sync push.
        var synced = await TimerEntryAsync();
        SyncMutation Mutation(Guid id, long version, TimeEntryInput input) => new(Guid.NewGuid(), "TimeEntry", id,
            version == 0 ? MutationOperation.Create : MutationOperation.Update, version,
            JsonSerializer.SerializeToElement(input, Json), null, device);
        now = fixture.Clock.GetUtcNow();
        var results = await PushAsync(client,
            Mutation(Guid.NewGuid(), 0, new(now.AddMinutes(-5), now, new(), 120)),
            Mutation(Guid.NewGuid(), 0, new(now.AddMinutes(-5), now, new(), 301)),
            Mutation(Guid.NewGuid(), 0, new(now.AddMinutes(-5), now, new(), 0)),
            Mutation(synced.Id, synced.Version, new(synced.StartedAt.AddSeconds(-1), synced.EndedAt, synced.Activity)),
            Mutation(synced.Id, synced.Version, new(synced.StartedAt, synced.EndedAt, synced.Activity, 91)),
            Mutation(synced.Id, synced.Version, new(synced.StartedAt.AddSeconds(60), synced.EndedAt, synced.Activity)));
        Assert.True(results[0].Applied, results[0].Detail);
        Assert.Equal(120, results[0].Data!.Value.GetProperty("durationSeconds").GetInt64());
        Assert.All(results[1..5], x => Assert.Equal("validation_error", x.ErrorCode));
        Assert.True(results[5].Applied, results[5].Detail);
        Assert.Equal(45, results[5].Data!.Value.GetProperty("durationSeconds").GetInt64());
        var narrowed = await PushAsync(client, Mutation(synced.Id, synced.Version + 1,
            new(synced.StartedAt.AddSeconds(60), synced.StartedAt.AddSeconds(90), synced.Activity, 30)));
        Assert.True(narrowed[0].Applied, narrowed[0].Detail);
        var stored = await ReadAsync<TimeEntryView>(await client.GetAsync($"api/v1/time-entries/{synced.Id}"));
        Assert.Equal(30, stored.DurationSeconds);
        Assert.Equal(TimeEntrySource.Timer, stored.Source);
    }

    [Fact]
    public async Task TimerSwitchStopsAndStartsAtTheSameInstant()
    {
        using var client = fixture.CreateClient(NextAddress());
        using var other = fixture.CreateClient(NextAddress());
        await LoginNewAsync(client, Guid.NewGuid());
        await LoginNewAsync(other, Guid.NewGuid());
        var start = await ReadAsync<SyncStatus>(await client.GetAsync("api/v1/sync/status"));
        var first = await PostAsync<TimerView>(client, "timer/start",
            new TimerStart(Guid.NewGuid(), Guid.NewGuid(), new(Description: "first")));
        fixture.Clock.Advance(30);
        var paused = await PostAsync<TimerView>(client, "timer/pause", new TimerCommand(first.Id, Guid.NewGuid(), first.Version));
        fixture.Clock.Advance(20);

        // Switching a paused session keeps only its tracked 30 s; the new session starts where the entry ends.
        var request = new TimerSwitch(first.Id, paused.Version, Guid.NewGuid(), Guid.NewGuid(), new(Description: "second", Tags: ["a"]));
        var second = await PostAsync<TimerView>(client, "timer/switch", request);
        Assert.Equal(request.NewId, second.Id);
        Assert.Equal(TimerStatus.Running, second.Status);
        Assert.Equal("second", second.Activity.Description);
        Assert.Equal(0, second.ElapsedSeconds);
        Assert.Equal(second.StartedAt, second.RunningSince);
        var retried = await PostAsync<TimerView>(client, "timer/switch", request);
        Assert.Equal(JsonSerializer.Serialize(second, Json), JsonSerializer.Serialize(retried, Json));

        fixture.Clock.Advance(15);
        var active = await ReadAsync<TimerView>(await client.GetAsync("api/v1/timer/active"));
        Assert.Equal(second.Id, active.Id);
        Assert.Equal(15, active.ElapsedSeconds);
        var third = await PostAsync<TimerView>(client, "timer/switch",
            new TimerSwitch(second.Id, second.Version, Guid.NewGuid(), Guid.NewGuid(), new(Description: "third")));

        Guid firstEntry, secondEntry;
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stoppedFirst = await db.Timers.SingleAsync(x => x.Id == first.Id);
            var stoppedSecond = await db.Timers.SingleAsync(x => x.Id == second.Id);
            Assert.Equal(TimerStatus.Stopped, stoppedFirst.Status);
            Assert.Equal(TimerStatus.Stopped, stoppedSecond.Status);
            var a = await db.TimeEntries.SingleAsync(x => x.Id == stoppedFirst.TimeEntryId);
            var b = await db.TimeEntries.SingleAsync(x => x.Id == stoppedSecond.TimeEntryId);
            (firstEntry, secondEntry) = (a.Id, b.Id);
            Assert.Equal(TimeEntrySource.Timer, a.Source);
            Assert.Equal("first", a.Description);
            Assert.Equal(30, a.DurationSeconds);
            Assert.Equal(first.StartedAt, a.StartedAt);
            Assert.Equal(second.StartedAt, a.EndedAt);
            Assert.Equal(stoppedFirst.EndedAt, a.EndedAt);
            Assert.Equal("second", b.Description);
            Assert.Equal(15, b.DurationSeconds);
            Assert.Equal(b.StartedAt, a.EndedAt);
            Assert.Equal(third.StartedAt, b.EndedAt);
            Assert.Equal(2, await db.TimeEntries.CountAsync(x => x.UserId == stoppedFirst.UserId));

            // Errors: a stopped session is not active, a stale version conflicts, unknown and foreign ids are missing.
            var notActive = await client.PostAsJsonAsync("api/v1/timer/switch",
                new TimerSwitch(first.Id, stoppedFirst.Version, Guid.NewGuid(), Guid.NewGuid(), new()), Json);
            Assert.Equal("invalid_timer_transition", await ErrorCodeAsync(notActive, HttpStatusCode.Conflict));
        }
        var stale = await client.PostAsJsonAsync("api/v1/timer/switch",
            new TimerSwitch(third.Id, third.Version + 1, Guid.NewGuid(), Guid.NewGuid(), new()), Json);
        Assert.Equal("version_conflict", await ErrorCodeAsync(stale, HttpStatusCode.Conflict));
        var unknown = await client.PostAsJsonAsync("api/v1/timer/switch",
            new TimerSwitch(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(), new()), Json);
        Assert.Equal("not_found", await ErrorCodeAsync(unknown, HttpStatusCode.NotFound));
        var foreign = await other.PostAsJsonAsync("api/v1/timer/switch",
            new TimerSwitch(third.Id, third.Version, Guid.NewGuid(), Guid.NewGuid(), new()), Json);
        Assert.Equal("not_found", await ErrorCodeAsync(foreign, HttpStatusCode.NotFound));
        var reused = await client.PostAsJsonAsync("api/v1/timer/switch",
            new TimerSwitch(third.Id, third.Version, Guid.NewGuid(), second.Id, new()), Json);
        Assert.Equal("timer_conflict", await ErrorCodeAsync(reused, HttpStatusCode.Conflict));

        // An invalid activity rolls the whole switch back: the current session keeps running.
        var foreignProject = await PostAsync<ProjectView>(other, "projects", new CreateResource<ProjectInput>(null, new("Foreign")));
        var invalid = await client.PostAsJsonAsync("api/v1/timer/switch",
            new TimerSwitch(third.Id, third.Version, Guid.NewGuid(), Guid.NewGuid(), new(ProjectId: foreignProject.Id)), Json);
        Assert.Equal("not_found", await ErrorCodeAsync(invalid, HttpStatusCode.NotFound));
        var tags = await client.PostAsJsonAsync("api/v1/timer/switch",
            new TimerSwitch(third.Id, third.Version, Guid.NewGuid(), Guid.NewGuid(), new(Tags: [" "])), Json);
        Assert.Equal(HttpStatusCode.BadRequest, tags.StatusCode);
        var still = await ReadAsync<TimerView>(await client.GetAsync("api/v1/timer/active"));
        Assert.Equal(third.Id, still.Id);
        Assert.Equal(third.Version, still.Version);

        // The feed carries what stop + start would: the stopped session, its entry and the new session.
        var feed = await ReadAsync<SyncPage>(await client.GetAsync($"api/v1/sync/pull?after={start.LatestCursor}&pageSize=250"));
        var latest = feed.Items.GroupBy(x => x.EntityId).ToDictionary(x => x.Key, x => x.Last());
        Assert.Equal(5, latest.Count);
        Assert.Equal("Stopped", latest[first.Id].Payload.GetProperty("status").GetString());
        Assert.Equal(firstEntry, latest[first.Id].Payload.GetProperty("timeEntryId").GetGuid());
        Assert.Equal("Stopped", latest[second.Id].Payload.GetProperty("status").GetString());
        Assert.Equal("Running", latest[third.Id].Payload.GetProperty("status").GetString());
        Assert.Equal("TimeEntry", latest[firstEntry].EntityType);
        Assert.Equal(30, latest[firstEntry].Payload.GetProperty("durationSeconds").GetInt64());
        Assert.Equal(15, latest[secondEntry].Payload.GetProperty("durationSeconds").GetInt64());
        Assert.Equal("TimerSession", latest[third.Id].EntityType);
        Assert.True(latest[second.Id].Cursor > latest[first.Id].Cursor);
    }

    [Fact]
    public async Task GoalsCrudSyncValidateAndStayPrivate()
    {
        using var owner = fixture.CreateClient(NextAddress());
        using var other = fixture.CreateClient(NextAddress());
        var device = Guid.NewGuid();
        await LoginNewAsync(owner, device);
        await LoginNewAsync(other, Guid.NewGuid());
        var start = await ReadAsync<SyncStatus>(await owner.GetAsync("api/v1/sync/status"));
        SyncMutation Mutation(Guid id, MutationOperation operation, long version, object? payload) =>
            new(Guid.NewGuid(), "Goal", id, operation, version,
                payload is null ? null : JsonSerializer.SerializeToElement(payload, Json), null, device);

        var category = await PostAsync<CategoryView>(owner, "categories", new CreateResource<CategoryInput>(null, new("Okuma")));
        var project = await PostAsync<ProjectView>(owner, "projects", new CreateResource<ProjectInput>(null, new("Kod")));
        var foreign = await PostAsync<CategoryView>(other, "categories", new CreateResource<CategoryInput>(null, new("Yabancı")));

        // REST create trims the title; the wire format uses enum names and the usual { id, data, version } view.
        var daily = await PostAsync<GoalView>(owner, "goals", new CreateResource<GoalInput>(null,
            new("  Günlük okuma ", GoalPeriod.Daily, 45, CategoryId: category.Id, Color: "#22aa88")));
        Assert.Equal("Günlük okuma", daily.Data.Title);
        Assert.Equal(1, daily.Version);
        using (var response = await owner.GetAsync($"api/v1/goals/{daily.Id}"))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var data = document.RootElement.GetProperty("data").GetProperty("data");
            Assert.Equal("Daily", data.GetProperty("period").GetString());
            Assert.Equal(45, data.GetProperty("targetMinutes").GetInt32());
            Assert.Equal(category.Id, data.GetProperty("categoryId").GetGuid());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("projectId").ValueKind);
            Assert.False(data.GetProperty("isArchived").GetBoolean());
        }

        // Sync create.
        var id = Guid.NewGuid();
        var weekly = new GoalInput("Haftalık kod", GoalPeriod.Weekly, 600, ProjectId: project.Id);
        var created = Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Create, 0, weekly)));
        Assert.True(created.Applied, created.Detail);
        Assert.Equal("Weekly", created.Data!.Value.GetProperty("data").GetProperty("period").GetString());
        Assert.Equal("duplicate_resource", Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Create, 0, weekly))).ErrorCode);

        // Field rules through sync and REST.
        var invalid = await PushAsync(owner,
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { Period = GoalPeriod.Daily, TargetMinutes = 1441 }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { TargetMinutes = 10_081 }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { TargetMinutes = 0 }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { CategoryId = category.Id }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { Title = "  " }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { Title = new string('x', 81) }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { Color = new string('x', 21) }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, new { title = "Bad period", period = "Monthly", targetMinutes = 10 }));
        Assert.All(invalid, x => Assert.Equal("validation_error", x.ErrorCode));
        Assert.Equal("validation_error", await ErrorCodeAsync(await owner.PostAsJsonAsync("api/v1/goals",
            new CreateResource<GoalInput>(null, new("Too long", GoalPeriod.Daily, 1441)), Json), HttpStatusCode.BadRequest));
        var links = await PushAsync(owner,
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { ProjectId = Guid.NewGuid() }),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, weekly with { ProjectId = null, CategoryId = foreign.Id }));
        Assert.All(links, x => Assert.Equal("not_found", x.ErrorCode));

        // Updates are versioned; archived goals are listed only on request; other accounts see nothing.
        var archived = await ReadAsync<GoalView>(await owner.PutAsJsonAsync($"api/v1/goals/{id}",
            new UpdateResource<GoalInput>(1, weekly with { IsArchived = true, TargetMinutes = 10_080 }), Json));
        Assert.Equal(2, archived.Version);
        Assert.Equal("version_conflict", Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Update, 1, weekly))).ErrorCode);
        Assert.Equal([daily.Id], (await ReadAsync<Page<GoalView>>(await owner.GetAsync("api/v1/goals"))).Items.Select(x => x.Id));
        Assert.Equal(2, (await ReadAsync<Page<GoalView>>(await owner.GetAsync("api/v1/goals?includeArchived=true"))).TotalCount);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"api/v1/goals/{id}")).StatusCode);
        Assert.Empty((await ReadAsync<Page<GoalView>>(await other.GetAsync("api/v1/goals?includeArchived=true"))).Items);

        // Deleting a linked category leaves the goal and its link, as for planner blocks and day templates.
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"api/v1/categories/{category.Id}?version=1")).StatusCode);
        Assert.Equal(category.Id, (await ReadAsync<GoalView>(await owner.GetAsync($"api/v1/goals/{daily.Id}"))).Data.CategoryId);

        Assert.True(Assert.Single(await PushAsync(owner, Mutation(id, MutationOperation.Delete, 2, null))).Applied);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"api/v1/goals/{id}")).StatusCode);
        var feed = await ReadAsync<SyncPage>(await owner.GetAsync($"api/v1/sync/pull?after={start.LatestCursor}&pageSize=250"));
        var changes = feed.Items.Where(x => x.EntityId == id).OrderBy(x => x.Cursor).ToArray();
        Assert.Equal([false, false, true], changes.Select(x => x.Deleted));
        Assert.All(changes, x => Assert.Equal("Goal", x.EntityType));
        Assert.Equal(10_080, changes[1].Payload.GetProperty("data").GetProperty("targetMinutes").GetInt32());
        var bootstrap = await ReadAsync<SyncPage>(await owner.GetAsync("api/v1/sync/bootstrap?pageSize=250"));
        Assert.Contains(bootstrap.Items, x => x.EntityType == "Goal" && x.EntityId == daily.Id && !x.Deleted);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"api/v1/goals/{daily.Id}?version=1")).StatusCode);
        Assert.Empty((await ReadAsync<Page<GoalView>>(await owner.GetAsync("api/v1/goals?includeArchived=true"))).Items);
    }

    [Fact]
    public async Task ProjectHourlyRateRoundTripsThroughRestAndSync()
    {
        using var client = fixture.CreateClient(NextAddress());
        var device = Guid.NewGuid();
        await LoginNewAsync(client, device);
        var start = await ReadAsync<SyncStatus>(await client.GetAsync("api/v1/sync/status"));

        var billed = await PostAsync<ProjectView>(client, "projects",
            new CreateResource<ProjectInput>(null, new("Müşteri", HourlyRate: 85.5m, Currency: "EUR")));
        Assert.Equal(85.5m, billed.Data.HourlyRate);
        Assert.Equal("EUR", billed.Data.Currency);
        using (var response = await client.GetAsync($"api/v1/projects/{billed.Id}"))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var data = document.RootElement.GetProperty("data").GetProperty("data");
            Assert.Equal(85.5m, data.GetProperty("hourlyRate").GetDecimal());
            Assert.Equal("EUR", data.GetProperty("currency").GetString());
        }

        // Older clients omit both fields.
        var legacy = await ReadAsync<ProjectView>(await client.PostAsJsonAsync("api/v1/projects", new { data = new { name = "Legacy" } }, Json));
        Assert.Null(legacy.Data.HourlyRate);
        Assert.Null(legacy.Data.Currency);

        foreach (var input in new ProjectInput[]
        {
            new("No currency", HourlyRate: 10m), new("Three decimals", HourlyRate: 12.345m, Currency: "USD"),
            new("Lowercase", HourlyRate: 10m, Currency: "usd"), new("Too high", HourlyRate: 1_000_000.01m, Currency: "USD"),
            new("Negative", HourlyRate: -1m, Currency: "USD"),
        })
            Assert.Equal("validation_error", await ErrorCodeAsync(
                await client.PostAsJsonAsync("api/v1/projects", new CreateResource<ProjectInput>(null, input), Json), HttpStatusCode.BadRequest));

        SyncMutation Mutation(Guid id, MutationOperation operation, long version, object payload) =>
            new(Guid.NewGuid(), "Project", id, operation, version, JsonSerializer.SerializeToElement(payload, Json), null, device);
        var id = Guid.NewGuid();
        var created = Assert.Single(await PushAsync(client, Mutation(id, MutationOperation.Create, 0,
            new ProjectInput("Sync", HourlyRate: 1_000_000m, Currency: "TRY"))));
        Assert.True(created.Applied, created.Detail);
        var rejected = await PushAsync(client, Mutation(Guid.NewGuid(), MutationOperation.Create, 0, new ProjectInput("Bad", HourlyRate: 5m)),
            Mutation(Guid.NewGuid(), MutationOperation.Create, 0, new ProjectInput("Bad", Currency: "EURO")));
        Assert.All(rejected, x => Assert.Equal("validation_error", x.ErrorCode));
        var cleared = Assert.Single(await PushAsync(client, Mutation(id, MutationOperation.Update, 1, new ProjectInput("Sync"))));
        Assert.True(cleared.Applied, cleared.Detail);

        var feed = await ReadAsync<SyncPage>(await client.GetAsync($"api/v1/sync/pull?after={start.LatestCursor}&pageSize=250"));
        var payloads = feed.Items.Where(x => x.EntityId == id).OrderBy(x => x.Cursor).Select(x => x.Payload.GetProperty("data")).ToArray();
        Assert.Equal(1_000_000m, payloads[0].GetProperty("hourlyRate").GetDecimal());
        Assert.Equal("TRY", payloads[0].GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, payloads[1].GetProperty("hourlyRate").ValueKind);
        Assert.Equal(85.5m, feed.Items.Single(x => x.EntityId == billed.Id).Payload.GetProperty("data").GetProperty("hourlyRate").GetDecimal());
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(85.50m, (await db.Projects.SingleAsync(x => x.Id == billed.Id)).HourlyRate);
    }

    [Fact]
    public async Task PremiumGatesAnalyticsAndTheDevelopmentGrantToggles()
    {
        using var client = fixture.CreateClient(NextAddress());
        var token = await LoginNewAsync(client, Guid.NewGuid());
        var today = DateOnly.FromDateTime(fixture.Clock.GetUtcNow().UtcDateTime);
        var report = $"api/v1/analytics/report?from={today.AddDays(-6):yyyy-MM-dd}&to={today:yyyy-MM-dd}&timeZone=UTC";

        var profile = await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"));
        Assert.Equal(new PremiumStatus(false, null, null, false), profile.Premium);
        using (var response = await client.GetAsync("api/v1/users/me"))
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var premium = document.RootElement.GetProperty("data").GetProperty("premium");
            Assert.False(premium.GetProperty("active").GetBoolean());
            Assert.Equal(JsonValueKind.Null, premium.GetProperty("expiresAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, premium.GetProperty("productId").ValueKind);
            Assert.False(premium.GetProperty("willRenew").GetBoolean());
        }
        Assert.Equal("premium_required", await ErrorCodeAsync(await client.GetAsync(report), HttpStatusCode.Forbidden));

        var granted = await PostAsync<PremiumStatus>(client, "billing/dev/premium", new DevPremiumRequest(true));
        Assert.True(granted.Active);
        Assert.Equal(BillingService.DevProductId, granted.ProductId);
        Assert.Equal(fixture.Clock.GetUtcNow() + BillingService.DevGrant, granted.ExpiresAt!.Value, TimeSpan.FromSeconds(1));
        Assert.Equal(granted, (await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"))).Premium);
        var updated = await ReadAsync<Profile>(await client.PutAsJsonAsync("api/v1/users/me",
            new UpdateProfileRequest("Premium", null, "Europe/Istanbul", "tr", DayOfWeek.Monday), Json));
        Assert.True(updated.Premium.Active);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(report)).StatusCode);
        // Without a RevenueCat secret key, refresh returns the stored state.
        Assert.Equal(granted, await PostAsync<PremiumStatus>(client, "billing/refresh", new { }));

        // Premium ends at its expiry.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var expired = fixture.Clock.GetUtcNow().AddSeconds(-1);
            await db.Users.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(u => u.PremiumExpiresAt, expired));
        }
        Assert.Equal("premium_required", await ErrorCodeAsync(await client.GetAsync(report), HttpStatusCode.Forbidden));
        Assert.False((await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"))).Premium.Active);

        var revoked = await PostAsync<PremiumStatus>(client, "billing/dev/premium", new DevPremiumRequest(false));
        Assert.Equal(new PremiumStatus(false, null, null, false), revoked);
        Assert.Equal("premium_required", await ErrorCodeAsync(await client.GetAsync(report), HttpStatusCode.Forbidden));
        using (var anonymous = fixture.CreateClient(NextAddress()))
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await anonymous.PostAsJsonAsync("api/v1/billing/dev/premium", new DevPremiumRequest(true), Json)).StatusCode);

        // Outside Development the grant does not exist.
        await using var staging = fixture.App.WithWebHostBuilder(builder => builder.UseEnvironment("Staging"));
        using var stagingClient = staging.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        stagingClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await stagingClient.GetAsync("api/v1/users/me")).StatusCode);
        Assert.Equal("not_found", await ErrorCodeAsync(
            await stagingClient.PostAsJsonAsync("api/v1/billing/dev/premium", new DevPremiumRequest(true), Json), HttpStatusCode.NotFound));
        Assert.False((await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"))).Premium.Active);
    }

    [Fact]
    public async Task RevenueCatWebhookAuthenticatesAndAppliesEventsInOrderOnce()
    {
        using var alice = fixture.CreateClient(NextAddress());
        using var bob = fixture.CreateClient(NextAddress());
        using var hook = fixture.CreateClient(NextAddress());
        await LoginNewAsync(alice, Guid.NewGuid());
        await LoginNewAsync(bob, Guid.NewGuid());
        var aliceId = (await ReadAsync<Profile>(await alice.GetAsync("api/v1/users/me"))).Id;
        var bobId = (await ReadAsync<Profile>(await bob.GetAsync("api/v1/users/me"))).Id;
        var settings = fixture.App.Services.GetRequiredService<BillingSettings>();
        var now = fixture.Clock.GetUtcNow();
        var origin = now.AddHours(-1);
        long At(int seconds) => origin.AddSeconds(seconds).ToUnixTimeMilliseconds();
        var expires = new DateTimeOffset(now.AddDays(30).UtcDateTime.Date, TimeSpan.Zero);

        async Task<HttpResponseMessage> Send(object body, string? authorization = ApiFixture.WebhookAuthorization)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/billing/revenuecat/webhook")
            {
                Content = JsonContent.Create(body)
            };
            if (authorization is not null)
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            return await hook.SendAsync(request);
        }
        async Task<WebhookOutcome> Deliver(object body) => (await ReadAsync<WebhookResult>(await Send(body))).Outcome;
        object Event(string id, string type, long at, string? user = null, long? expiresAt = null, string[]? entitlements = null,
            string product = "monthly", string[]? aliases = null, string[]? from = null, string[]? to = null) => new
        {
            api_version = "1.0",
            @event = new
            {
                id, type, app_user_id = user ?? aliceId.ToString(), original_app_user_id = user ?? aliceId.ToString(),
                aliases = aliases ?? [user ?? aliceId.ToString()], entitlement_ids = entitlements ?? ["premium"], product_id = product,
                expiration_at_ms = expiresAt, event_timestamp_ms = at, environment = "SANDBOX",
                transferred_from = from, transferred_to = to, store = "APP_STORE"
            }
        };
        async Task<PremiumStatus> Premium(HttpClient client) => (await ReadAsync<Profile>(await client.GetAsync("api/v1/users/me"))).Premium;
        var purchase = Event("evt-" + Guid.NewGuid(), "INITIAL_PURCHASE", At(10), "$RCAnonymousID:abc", expires.ToUnixTimeMilliseconds(),
            aliases: ["$RCAnonymousID:abc", aliceId.ToString()]);

        // Authentication: the header must equal the configured value exactly.
        Assert.Equal("unauthorized", await ErrorCodeAsync(await Send(purchase, null), HttpStatusCode.Unauthorized));
        Assert.Equal("unauthorized", await ErrorCodeAsync(await Send(purchase, "Bearer wrong"), HttpStatusCode.Unauthorized));
        Assert.Equal("unauthorized", await ErrorCodeAsync(await Send(purchase, ApiFixture.WebhookAuthorization + "x"), HttpStatusCode.Unauthorized));
        Assert.Equal("validation_error", await ErrorCodeAsync(await Send(new { hello = "world" }), HttpStatusCode.BadRequest));
        Assert.Equal("validation_error", await ErrorCodeAsync(await Send(new { @event = new { type = "RENEWAL" } }), HttpStatusCode.BadRequest));
        Assert.False((await Premium(alice)).Active);

        // Acknowledged without changes: test events, anonymous or unknown users, other entitlements, billing issues.
        Assert.Equal(WebhookOutcome.Ignored, await Deliver(Event("evt-" + Guid.NewGuid(), "TEST", At(1), "$RCAnonymousID:test")));
        Assert.Equal(WebhookOutcome.Ignored, await Deliver(Event("evt-" + Guid.NewGuid(), "INITIAL_PURCHASE", At(2), "$RCAnonymousID:x",
            expires.ToUnixTimeMilliseconds())));
        Assert.Equal(WebhookOutcome.Ignored, await Deliver(Event("evt-" + Guid.NewGuid(), "INITIAL_PURCHASE", At(3), Guid.NewGuid().ToString(),
            expires.ToUnixTimeMilliseconds())));
        Assert.Equal(WebhookOutcome.Ignored, await Deliver(Event("evt-" + Guid.NewGuid(), "INITIAL_PURCHASE", At(4),
            expiresAt: expires.ToUnixTimeMilliseconds(), entitlements: ["pro"])));
        Assert.False((await Premium(alice)).Active);

        // The purchase is found through the aliases; a repeated delivery is a no-op even with another body.
        Assert.Equal(WebhookOutcome.Applied, await Deliver(purchase));
        Assert.Equal(new PremiumStatus(true, expires, "monthly", true), await Premium(alice));
        var duplicateId = JsonSerializer.SerializeToElement(purchase).GetProperty("event").GetProperty("id").GetString()!;
        Assert.Equal(WebhookOutcome.Duplicate, await Deliver(purchase));
        Assert.Equal(WebhookOutcome.Duplicate, await Deliver(Event(duplicateId, "EXPIRATION", At(100), expiresAt: At(100))));
        Assert.True((await Premium(alice)).Active);
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync(
            $"api/v1/analytics/report?from={DateOnly.FromDateTime(now.UtcDateTime):yyyy-MM-dd}&to={DateOnly.FromDateTime(now.UtcDateTime):yyyy-MM-dd}&timeZone=UTC")).StatusCode);

        // Ordering: an event older than the last applied one changes nothing.
        Assert.Equal(WebhookOutcome.Applied, await Deliver(Event("evt-" + Guid.NewGuid(), "CANCELLATION", At(20), expiresAt: expires.ToUnixTimeMilliseconds())));
        Assert.Equal(new PremiumStatus(true, expires, "monthly", false), await Premium(alice));
        Assert.Equal(WebhookOutcome.Stale, await Deliver(Event("evt-" + Guid.NewGuid(), "RENEWAL", At(15), expiresAt: expires.AddDays(30).ToUnixTimeMilliseconds())));
        Assert.Equal(WebhookOutcome.Ignored, await Deliver(Event("evt-" + Guid.NewGuid(), "BILLING_ISSUE", At(25))));
        Assert.Equal(new PremiumStatus(true, expires, "monthly", false), await Premium(alice));

        Assert.Equal(WebhookOutcome.Applied, await Deliver(Event("evt-" + Guid.NewGuid(), "EXPIRATION", At(30), expiresAt: At(30))));
        Assert.Equal(new PremiumStatus(false, DateTimeOffset.FromUnixTimeMilliseconds(At(30)), "monthly", false), await Premium(alice));
        Assert.Equal(WebhookOutcome.Applied, await Deliver(Event("evt-" + Guid.NewGuid(), "UNCANCELLATION", At(40),
            expiresAt: expires.ToUnixTimeMilliseconds(), product: "yearly")));
        Assert.Equal(new PremiumStatus(true, expires, "yearly", true), await Premium(alice));

        // Transfer: the sender loses premium and the receiver gets it.
        Assert.Equal(WebhookOutcome.Applied, await Deliver(Event("evt-" + Guid.NewGuid(), "TRANSFER", At(50), "$RCAnonymousID:t",
            entitlements: [], from: [aliceId.ToString(), "$RCAnonymousID:t"], to: [bobId.ToString()])));
        Assert.Equal(new PremiumStatus(false, null, null, false), await Premium(alice));
        Assert.Equal(new PremiumStatus(true, expires, "yearly", true), await Premium(bob));

        // With a secret key the subscriber is read from the REST API instead of the payload; on failure the payload is used.
        settings.SecretApiKey = "sk_integration";
        try
        {
            var later = new DateTimeOffset(now.AddDays(90).UtcDateTime.Date, TimeSpan.Zero);
            fixture.RevenueCat.Set(bobId, later, "yearly", unsubscribed: true);
            Assert.Equal(WebhookOutcome.Applied, await Deliver(Event("evt-" + Guid.NewGuid(), "RENEWAL", At(60), bobId.ToString(),
                expires.ToUnixTimeMilliseconds())));
            Assert.Equal(new PremiumStatus(true, later, "yearly", false), await Premium(bob));
            Assert.Contains($"Bearer sk_integration https://api.revenuecat.com/v1/subscribers/{bobId}", fixture.RevenueCat.Requests);

            fixture.RevenueCat.Remove(aliceId);
            Assert.Equal(WebhookOutcome.Applied, await Deliver(Event("evt-" + Guid.NewGuid(), "NON_RENEWING_PURCHASE", At(70),
                product: "lifetime")));
            Assert.Equal(new PremiumStatus(true, PremiumRules.Lifetime, "lifetime", false), await Premium(alice));

            // Refresh reads the caller; an unreachable RevenueCat is 503 billing_unavailable.
            Assert.Equal("billing_unavailable", await ErrorCodeAsync(
                await alice.PostAsJsonAsync("api/v1/billing/refresh", new { }, Json), HttpStatusCode.ServiceUnavailable));
            fixture.RevenueCat.SetNone(aliceId);
            Assert.Equal(new PremiumStatus(false, null, null, false), await PostAsync<PremiumStatus>(alice, "billing/refresh", new { }));
            // The refresh reflects everything up to now, so a delayed older event is ignored.
            Assert.Equal(WebhookOutcome.Stale, await Deliver(Event("evt-" + Guid.NewGuid(), "RENEWAL", At(80),
                expiresAt: expires.ToUnixTimeMilliseconds())));
            Assert.False((await Premium(alice)).Active);
        }
        finally
        {
            settings.SecretApiKey = "";
        }

        // Without a configured authorization the endpoint does not exist.
        settings.WebhookAuthorization = "";
        try
        {
            Assert.Equal("not_found", await ErrorCodeAsync(await Send(purchase), HttpStatusCode.NotFound));
        }
        finally
        {
            settings.WebhookAuthorization = ApiFixture.WebhookAuthorization;
        }

        // Maintenance prunes old event ids only.
        var oldId = "evt-old-" + Guid.NewGuid();
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(await db.RevenueCatEvents.AnyAsync(x => x.Id == duplicateId));
            db.RevenueCatEvents.Add(new RevenueCatEvent { Id = oldId, ReceivedAt = now - MaintenanceService.WebhookEventRetention - TimeSpan.FromHours(1) });
            await db.SaveChangesAsync();
        }
        var result = await fixture.App.Services.GetRequiredService<MaintenanceService>().RunAsync(CancellationToken.None);
        Assert.True(result.WebhookEvents >= 1, result.ToString());
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.RevenueCatEvents.AnyAsync(x => x.Id == oldId));
            Assert.True(await db.RevenueCatEvents.AnyAsync(x => x.Id == duplicateId));
        }
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{response.StatusCode} {body}");
            using var problem = JsonDocument.Parse(body);
            return problem.RootElement.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
        }
    }

    private static int addresses;

    private static IPAddress NextAddress()
    {
        var next = Interlocked.Increment(ref addresses);
        return new IPAddress([10, 20, (byte)(next >> 8), (byte)next]);
    }

    private static Task<MutationResult[]> PushAsync(HttpClient client, params SyncMutation[] mutations) =>
        PostAsync<MutationResult[]>(client, "sync/push", new SyncPush(mutations));

    private static async Task<TokenPair> LoginNewAsync(HttpClient client, Guid device, string? email = null)
    {
        email ??= NewEmail();
        var response = await client.PostAsJsonAsync("api/v1/auth/register",
            new RegisterRequest(email, Password, "tracker", "Tracker"), Json);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await LoginAsync(client, device, email);
    }

    private static async Task<TokenPair> LoginAsync(HttpClient client, Guid device, string email)
    {
        var token = await PostAsync<TokenPair>(client, "auth/login", new LoginRequest(email, Password, device, "Test device"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        return token;
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string route, object request) =>
        await ReadAsync<T>(await client.PostAsJsonAsync("api/v1/" + route, request, Json));

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {body}");
            return JsonSerializer.Deserialize<ApiResponse<T>>(body, Json)!.Data;
        }
    }

    private static string NewEmail() => Guid.NewGuid().ToString("N") + "@example.com";
}
