using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Data;

namespace PulseBoard.Web.Demo;

public sealed class DemoOptions
{
    public bool Enabled { get; set; }
    public string Email { get; set; } = "demo@pulseboard.test";
    public string Password { get; set; } = "";
    /// <summary>Base URL of this app, used for the built-in flaky endpoint monitor.</summary>
    public string BaseUrl { get; set; } = "http://localhost:5140";
}

/// <summary>
/// Seeds a demo account with real monitors plus 30 days of generated history, so the charts
/// have something to show on first run. Live probing takes over immediately after.
/// </summary>
public static class DemoData
{
    public static async Task SeedAsync(IServiceProvider sp, DemoOptions options, CancellationToken ct = default)
    {
        if (!options.Enabled || string.IsNullOrEmpty(options.Password)) return;

        var users = sp.GetRequiredService<UserManager<AppUser>>();
        if (await users.FindByEmailAsync(options.Email) is not null) return;

        var user = new AppUser
        {
            UserName = options.Email, Email = options.Email, EmailConfirmed = true,
            StatusSlug = "demo", StatusTitle = "PulseBoard demo services",
        };
        var created = await users.CreateAsync(user, options.Password);
        if (!created.Succeeded) throw new InvalidOperationException(string.Join("; ", created.Errors.Select(e => e.Description)));

        var db = sp.GetRequiredService<AppDbContext>();
        var now = sp.GetRequiredService<TimeProvider>().GetUtcNow();
        var rng = new Random(42);

        (string Name, string Url, int BaseMs, int Interval, bool Generate)[] seeds =
        [
            ("GitHub", "https://github.com", 180, 60, true),
            ("GitHub API", "https://api.github.com", 120, 60, true),
            (".NET website", "https://dotnet.microsoft.com", 240, 120, true),
            ("npm registry", "https://registry.npmjs.org", 90, 60, true),
            ("Flaky demo API", $"{options.BaseUrl.TrimEnd('/')}/demo/flaky", 60, 30, false),
        ];

        foreach (var s in seeds)
        {
            var monitor = new UptimeMonitor(user.Id, s.Name, new Uri(s.Url), ProbeMethod.Get, s.Interval, 10, null, true,
                now.AddDays(-30));
            monitor.CheckNow(now);
            db.Monitors.Add(monitor);
            if (s.Generate) GenerateHistory(db, monitor.Id, s.BaseMs, now, rng);
        }

        await db.SaveChangesAsync(ct);
    }

    private static void GenerateHistory(AppDbContext db, Guid monitorId, int baseMs, DateTimeOffset now, Random rng)
    {
        // One synthetic check every 15 minutes for 30 days, with a couple of short outages.
        var outages = Enumerable.Range(0, rng.Next(1, 4))
            .Select(_ => now.AddDays(-rng.Next(1, 29)).AddMinutes(-rng.Next(0, 1440)))
            .Select(start => (Start: start, End: start.AddMinutes(rng.Next(20, 95))))
            .ToList();

        foreach (var (start, end) in outages)
        {
            var incident = new Incident(monitorId, start, rng.Next(2) == 0 ? "HTTP 503 Service Unavailable" : "Timed out after 10s");
            incident.Resolve(end);
            db.Incidents.Add(incident);
        }

        for (var t = now.AddDays(-30); t < now.AddMinutes(-5); t = t.AddMinutes(15))
        {
            var down = outages.Any(o => t >= o.Start && t < o.End);
            var daily = Math.Sin(t.Hour / 24.0 * Math.PI * 2) * baseMs * 0.15; // busier afternoons
            var ms = Math.Max(20, (int)(baseMs + daily + rng.NextDouble() * baseMs * 0.4 + (rng.Next(60) == 0 ? baseMs * 2 : 0)));
            ProbeOutcome outcome = down ? new Unhealthy(503, ms, "HTTP 503 Service Unavailable") : new Healthy(200, ms);
            db.Checks.Add(new CheckResult(monitorId, t, outcome));
        }
    }

    /// <summary>An endpoint that is down 3 minutes out of every 10 — lets you watch incidents open and close live.</summary>
    public static void MapFlakyEndpoint(this WebApplication app) =>
        app.MapGet("/demo/flaky", async (TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            await Task.Delay(Random.Shared.Next(30, 160), ct);
            return now.Minute % 10 < 3
                ? Results.Problem("Scheduled demo outage", statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(new { status = "ok", at = now });
        }).ExcludeFromDescription();
}
