using FluentValidation;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Synchronization;
using LifeTracker.Api.Validators;
using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using LifeTracker.Api.Authentication;
using LifeTracker.Api.Common;
using LifeTracker.Api.Data;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var connection = config.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connection))
    throw new InvalidOperationException("Configure ConnectionStrings__DefaultConnection.");

var jwt = JwtSettings.Read(config, builder.Environment.IsProduction());
EmailSettings.Read(config, builder.Environment.IsDevelopment());
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 1_048_576);
builder.Services.AddSingleton(jwt);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TokenIssuer>();
builder.Services.AddSingleton<AccountEmail>();
builder.Services.AddSingleton<AccountThrottle>();
builder.Services.AddSingleton<EmailOutboxSignal>();
builder.Services.AddSingleton<IEmailTransport, SmtpEmailTransport>();
builder.Services.AddSingleton<EmailDispatcher>();
builder.Services.AddHostedService(services => services.GetRequiredService<EmailDispatcher>());
builder.Services.AddSingleton<MaintenanceService>();
builder.Services.AddHostedService(services => services.GetRequiredService<MaintenanceService>());
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddScoped<AccountsService>();
builder.Services.AddScoped<WorkService>();
builder.Services.AddScoped<TimerService>();
builder.Services.AddScoped<SyncService>();
builder.Services.AddScoped<AnalyticsService>();
builder.Services.AddSingleton(BillingSettings.Read(config));
builder.Services.AddScoped<BillingService>();
builder.Services.AddHttpClient<RevenueCatClient>(client =>
{
    client.BaseAddress = RevenueCatClient.BaseAddress;
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<IValidator<ActivityInput>, ActivityValidator>();

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connection));
builder.Services.AddHealthChecks().AddCheck<DatabaseHealth>("postgresql", tags: ["ready"]);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    context.ProblemDetails.Extensions.TryAdd("traceId", context.HttpContext.TraceIdentifier);
    context.ProblemDetails.Extensions.TryAdd("errorCode", context.ProblemDetails.Status switch
    {
        400 => "validation_error", 401 => "unauthorized", 403 => "forbidden", 404 => "not_found",
        429 => "rate_limited", _ => "http_error"
    });
    context.ProblemDetails.Extensions.TryAdd("errors",
        context.ProblemDetails is ValidationProblemDetails validation ? validation.Errors : new Dictionary<string, string[]>());
});
builder.Services.AddControllers().AddJsonOptions(options =>
    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT"
    });
    options.OperationFilter<BearerOperationFilter>();
});
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    var origins = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
}));
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var proxy in config.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
        options.KnownProxies.Add(IPAddress.Parse(proxy));
    foreach (var network in ClientAddress.Networks(config.GetSection("ReverseProxy:KnownNetworks")))
        options.KnownIPNetworks.Add(network);
});
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.MapInboundClaims = false;
    options.IncludeErrorDetails = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidIssuer = jwt.Issuer,
        ValidateAudience = true, ValidAudience = jwt.Audience,
        ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15),
        ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(jwt.Key),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
    };
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = async context =>
        {
            if (!Guid.TryParse(context.Principal?.FindFirst("sub")?.Value, out var user) ||
                !Guid.TryParse(context.Principal?.FindFirst("sid")?.Value, out var session) ||
                !Guid.TryParse(context.Principal?.FindFirst("device")?.Value, out var device))
            {
                context.Fail("Invalid session.");
                return;
            }

            var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
            var now = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            if (!await db.Sessions.AnyAsync(x => x.Id == session && x.UserId == user && x.DeviceId == device &&
                x.RevokedAt == null && x.ExpiresAt > now, context.HttpContext.RequestAborted))
                context.Fail("Invalid session.");
        }
    };
});
builder.Services.AddAuthorization();
builder.Services.AddHttpsRedirection(options => options.HttpsPort = 443);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context => RateLimitPartition.GetSlidingWindowLimiter(
        ClientAddress.Partition(context.Connection.RemoteIpAddress),
        _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 30, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6
        }));
    options.AddPolicy("sync", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst("sub")?.Value ?? ClientAddress.Partition(context.Connection.RemoteIpAddress),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
    // RevenueCat delivers from a few addresses, so the webhook gets a larger per-address budget than sign-in.
    options.AddPolicy("webhook", context => RateLimitPartition.GetSlidingWindowLimiter(
        ClientAddress.Partition(context.Connection.RemoteIpAddress),
        _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 120, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6
        }));
    // Refresh calls the RevenueCat API, so billing actions get a small per-user budget.
    options.AddPolicy("billing", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst("sub")?.Value ?? ClientAddress.Partition(context.Connection.RemoteIpAddress),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
    // Every authenticated request also counts against a per-user budget; anonymous endpoints use the auth policy.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.User.FindFirst("sub")?.Value is { } user
            ? RateLimitPartition.GetFixedWindowLimiter("user:" + user,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1) })
            : RateLimitPartition.GetNoLimiter("anonymous"));
});

var app = builder.Build();
if (args.Contains("--migrate", StringComparer.Ordinal))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    return;
}

// TEMPORARY (Development only): /debug/ip shows the proxy chain; remove once ReverseProxy settings are final.
if (app.Environment.IsDevelopment())
    app.UseProxyDiagnosticsCapture();
app.UseForwardedHeaders();
app.UseSecurityHeaders();
app.UseHealthRestriction(config);
app.UseExceptionHandler();
app.UseStatusCodePages();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();
app.MapAppLinks(config);
app.MapLegalPages(config);
if (app.Environment.IsDevelopment())
    app.MapProxyDiagnostics();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

var port = Environment.GetEnvironmentVariable("PORT");

if (!string.IsNullOrWhiteSpace(port))
{
    app.Run($"http://0.0.0.0:{port}");
}
else
{
    app.Run();
}
public partial class Program;

internal sealed class DatabaseHealth(IServiceScopeFactory scopes) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
    }
}
