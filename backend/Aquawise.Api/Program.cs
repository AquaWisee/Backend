// AQUAWISE API: ASP.NET Core backend (PRD §6.1).
// Day 1: SQL migrations, auth (JWT + refresh tokens), F11 CRUD APIs, MQTT ingestion.
// Day 2: roll-ups, device status sweep, SignalR live events, readings and dashboard APIs.
// Day 3: rules engine, alert de-duplication, alert and threshold APIs.
// Day 4: work orders and their status rules, notifications + FCM push, photo storage (Supabase).
// Day 5: calibration and accuracy records, water rates and cost estimates, PDF/CSV reports.
// Day 6: AI-assisted summary (F10), settings and audit log, retention, rate limits.

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Aquawise.Api.Ai;
using Aquawise.Api.Alerts;
using Aquawise.Api.Auth;
using Aquawise.Api.Common;
using Aquawise.Api.Data;
using Aquawise.Api.Endpoints;
using Aquawise.Api.Ingestion;
using Aquawise.Api.Monitoring;
using Aquawise.Api.Notifications;
using Aquawise.Api.Realtime;
using Aquawise.Api.Reports;
using Aquawise.Api.Storage;
using Aquawise.Api.WorkOrders;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var connectionString = config.GetConnectionString("Aquawise")
    ?? throw new InvalidOperationException("ConnectionStrings:Aquawise is not set.");
var jwt = config.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();

// ---------------------------------------------------------------- options
builder.Services.AddSingleton(jwt);
builder.Services.AddSingleton(config.GetSection("Mqtt").Get<MqttOptions>() ?? new MqttOptions());
builder.Services.AddSingleton(config.GetSection("Bootstrap").Get<BootstrapOptions>() ?? new BootstrapOptions());

// ---------------------------------------------------------------- data
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
builder.Services.AddDbContext<AquawiseDbContext>(o => o
    .UseNpgsql(connectionString, AquawiseDbContext.ConfigureNpgsql)
    .UseSnakeCaseNamingConvention());
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<SettingsService>();

// ---------------------------------------------------------------- auth (NFR-8, NFR-9)
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = new TokenService(jwt).ValidationParameters();
    o.Events = new JwtBearerEvents
    {
        // Browsers can't set headers on WebSockets: SignalR sends ?access_token= on /hubs.
        OnMessageReceived = ctx =>
        {
            var token = ctx.Request.Query["access_token"];
            if (!string.IsNullOrEmpty(token) && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                ctx.Token = token;
            return Task.CompletedTask;
        },
    };
});
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Admin, p => p.RequireRole(RoleNames.Admin))
    .AddPolicy(Policies.WebStaff, p => p.RequireRole(RoleNames.Admin, RoleNames.FacilityManager, RoleNames.Supervisor))
    .AddPolicy(Policies.FacilityManager, p => p.RequireRole(RoleNames.FacilityManager))
    .AddPolicy(Policies.Supervisor, p => p.RequireRole(RoleNames.Supervisor))
    .AddPolicy(Policies.Technician, p => p.RequireRole(RoleNames.Technician))
    .AddPolicy(Policies.CalibrationView, p => p.RequireRole(RoleNames.Admin, RoleNames.FacilityManager))
    // Every endpoint needs a signed-in user unless it opts out with AllowAnonymous.
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser().Build());

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(RateLimits.Login, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    o.AddPolicy(RateLimits.Uploads, http => PerUser(http, 30));
    o.AddPolicy(RateLimits.Heavy, http => PerUser(http, 10));

    // Signed-in user when known (these endpoints need auth), else the client IP.
    static RateLimitPartition<string> PerUser(HttpContext http, int perMinute) =>
        RateLimitPartition.GetFixedWindowLimiter(
            http.User.FindFirst(AuthClaims.Subject)?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) });
});

// The API sits behind Caddy (port 8080 is not published), so trust its X-Forwarded-* headers.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

// Vue dev server during development; in production the web app is same-origin via Caddy.
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(config.GetSection("Cors:Origins").Get<string[]>() ?? [])
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

// ---------------------------------------------------------------- HTTP / JSON / docs
builder.Services.ConfigureHttpJsonOptions(o =>
{
    // Enums travel as UPPER_SNAKE strings, same as the database (PRD §7.1).
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper));
});
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ProblemExceptionHandler>();
builder.Services.AddOpenApi(o => o.AddDocumentTransformer<BearerSecurityTransformer>());

// ---------------------------------------------------------------- MQTT ingestion (F1)
builder.Services.AddSingleton<IngestionStatus>();
builder.Services.AddScoped<IngestionProcessor>();
builder.Services.AddHostedService<MqttIngestionService>();
builder.Services.AddScoped<RollupWriter>();

// ---------------------------------------------------------------- monitoring, alerts, live updates (F2–F5)
builder.Services.AddSingleton<MonitoringLock>();
builder.Services.AddSingleton<MonitoringConfigCache>();
builder.Services.AddScoped<TelemetryMonitor>();
builder.Services.AddScoped<RulesEngine>();
builder.Services.AddScoped<AlertService>();
builder.Services.AddScoped<LiveEvents>();
builder.Services.AddHostedService<MonitoringSweepService>();
builder.Services.AddSignalR().AddJsonProtocol(o =>
    o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper)));

// ---------------------------------------------------------------- work orders, storage, push, reports (F6–F9)
builder.Services.AddStorage(config, builder.Environment);
builder.Services.AddSingleton(config.GetSection("Firebase").Get<FirebaseOptions>() ?? new FirebaseOptions());
builder.Services.AddSingleton<PushQueue>();
builder.Services.AddHostedService<FcmPushWorker>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<WorkOrderService>();
builder.Services.AddScoped<ReportBuilder>();
var aiProvider = builder.Services.AddAiSummaries(config);
// Free for organisations under USD 1M revenue (capstone/academic use qualifies).
QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

var app = builder.Build();

// ---------------------------------------------------------------- startup tasks
if (config.GetValue("Database:MigrateOnStartup", true))
{
    var migrator = new SqlMigrator(connectionString, app.Services.GetRequiredService<ILogger<SqlMigrator>>());
    await migrator.MigrateAsync();
}
await AdminSeeder.SeedAsync(app.Services);
app.Logger.LogInformation("File storage: {Provider}", app.Services.GetRequiredService<IStorageService>().Provider);
app.Logger.LogInformation("AI summaries: {Provider}", aiProvider);

// ---------------------------------------------------------------- pipeline
app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

if (config.GetValue("ApiDocs:Enabled", true))
{
    app.MapOpenApi().AllowAnonymous();                              // /openapi/v1.json
    app.MapScalarApiReference(o => o                                // /scalar
        .WithTitle("AQUAWISE API")
        .AddPreferredSecuritySchemes([BearerSecurityTransformer.SchemeName]))
        .AllowAnonymous();
}

app.MapGet("/health", async (AquawiseDbContext db, IngestionStatus mqtt, CancellationToken ct) =>
{
    var dbOk = await db.Database.CanConnectAsync(ct);
    var body = new
    {
        status = dbOk ? "ok" : "degraded",
        database = dbOk ? "ok" : "unreachable",
        mqtt = new { connected = mqtt.Connected, lastMessageAt = mqtt.LastMessageAt, messages = Interlocked.Read(ref mqtt.MessagesHandled) },
        version = typeof(Program).Assembly.GetName().Version?.ToString(),
        time = DateTimeOffset.UtcNow,
    };
    return dbOk ? Results.Ok(body) : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous().ExcludeFromDescription();

var api = app.MapGroup("/api");
api.MapGet("/", () => Results.Ok(new { name = "AQUAWISE API", docs = "/scalar" }))
   .AllowAnonymous().ExcludeFromDescription();
api.MapAuthEndpoints();
api.MapUserEndpoints();
api.MapFacilityEndpoints();
api.MapEquipmentEndpoints();
api.MapDeviceEndpoints();
api.MapReadingEndpoints();
api.MapDashboardEndpoints();
api.MapAlertEndpoints();
api.MapRuleEndpoints();
api.MapWorkOrderEndpoints();
api.MapNotificationEndpoints();
api.MapCalibrationEndpoints();
api.MapCostEndpoints();
api.MapReportEndpoints();
api.MapAiSummaryEndpoints();
api.MapSettingsEndpoints();
api.MapLocalFiles();

app.MapHub<LiveHub>("/hubs/live");

app.Run();

/// <summary>Exposed for integration tests (WebApplicationFactory).</summary>
public partial class Program;
