using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using PulseBoard.Infrastructure;
using PulseBoard.Infrastructure.Data;
using PulseBoard.Infrastructure.Scheduling;
using PulseBoard.Web.Demo;
using PulseBoard.Web.Endpoints;
using PulseBoard.Web.Realtime;

var builder = WebApplication.CreateBuilder(args);

// ---- Infrastructure: database, HTTP probe, background scheduler ----
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddSingleton<IMonitorEvents, SignalRMonitorEvents>();
builder.Services.Configure<DemoOptions>(builder.Configuration.GetSection("Demo"));

// ---- Identity: cookie auth for the dashboard, built-in /register and /login endpoints ----
builder.Services.AddAuthorization();
builder.Services.AddIdentityApiEndpoints<AppUser>(o =>
    {
        o.User.RequireUniqueEmail = true;
        o.Password.RequiredLength = 10;
        // Length over composition rules (NIST SP 800-63B)
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
    })
    .AddEntityFrameworkStores<AppDbContext>();
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "pb.auth";
    o.Cookie.SameSite = SameSiteMode.Strict; // the API is same-origin only; blocks cross-site form posts
    o.Cookie.HttpOnly = true;
    o.SlidingExpiration = true;
    o.ExpireTimeSpan = TimeSpan.FromDays(7);
    o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
});

// ---- Web API plumbing ----
builder.Services.AddValidation();
// The dashboard sends enums by name ("Get", "Head"); numbers still work.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<UserGoneHandler>();
builder.Services.AddOpenApi();
builder.Services.AddOutputCache();
builder.Services.AddSignalR();
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database");
var authPermits = builder.Configuration.GetValue("RateLimiting:AuthPerMinute", 10);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = authPermits, Window = TimeSpan.FromMinutes(1) }));
    o.AddPolicy("test-email", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 3, Window = TimeSpan.FromMinutes(10) }));
});

// ---- Observability: traces + metrics; exported over OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set ----
var otel = builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddSource("PulseBoard"))
    .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddMeter("System.Runtime", "PulseBoard.Scheduler"));
if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
    otel.UseOtlpExporter();

var app = builder.Build();

// ---- Database + demo data ----
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    // SQLite ships with EF Core migrations; for PostgreSQL the schema is created directly (provider-specific migrations are on the roadmap).
    if (db.Database.IsSqlite()) await db.Database.MigrateAsync();
    else await db.Database.EnsureCreatedAsync();
    await DemoData.SeedAsync(scope.ServiceProvider, app.Configuration.GetSection("Demo").Get<DemoOptions>() ?? new());
}

app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment()) app.UseHsts();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseOutputCache();

app.MapOpenApi();
app.MapHealthChecks("/health");
app.MapHub<MonitorHub>("/hubs/monitors");
app.MapPulseBoardApi();
if (app.Configuration.GetValue<bool>("Demo:Enabled")) app.MapFlakyEndpoint();

// Clean URLs for the static pages
app.MapFallbackToFile("/app", "app.html");
app.MapFallbackToFile("/login", "login.html");
app.MapFallbackToFile("/status/{slug}", "status.html");

await app.RunAsync();

public partial class Program;

