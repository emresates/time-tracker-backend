using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LifeTracker.Api.Authentication;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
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

    public async Task InitializeAsync()
    {
        await database.StartAsync();
        SetEnvironment("ConnectionStrings__DefaultConnection", database.GetConnectionString());
        SetEnvironment("Jwt__Issuer", "integration-tests");
        SetEnvironment("Jwt__Audience", "integration-tests");
        SetEnvironment("Jwt__SigningKey", TokenIssuer.NewSecret());
        App = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Development")
            .ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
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
