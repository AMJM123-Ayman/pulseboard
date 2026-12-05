using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Data;
using PulseBoard.Infrastructure.Probing;
using PulseBoard.Infrastructure.Scheduling;
using PulseBoard.Web.Endpoints;

namespace PulseBoard.Tests;

/// <summary>Runs the real app in memory with its own SQLite file, the scheduler loop off and a scripted probe.</summary>
public sealed class PulseBoardFactory : WebApplicationFactory<Program>
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"pulseboard-test-{Guid.NewGuid():N}.db");
    public FakeProbe Probe { get; } = new();
    /// <summary>Extra service overrides for a specific test class.</summary>
    public Action<IServiceCollection>? ConfigureTestServices { get; set; }
    public RecordingEvents Events { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Default", $"Data Source={_db}");
        builder.UseSetting("Scheduler:Enabled", "false");
        builder.UseSetting("Demo:Enabled", "false");
        builder.UseSetting("RateLimiting:AuthPerMinute", "1000");
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<IProbe>();
            s.AddSingleton<IProbe>(Probe);
            s.RemoveAll<IMonitorEvents>();
            s.AddSingleton<IMonitorEvents>(Events);
            ConfigureTestServices?.Invoke(s);
        });
    }

    public async Task<HttpClient> SignedInClientAsync(string email)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var creds = new { email, password = "correct-horse-battery" };
        (await client.PostAsJsonAsync("/api/auth/register", creds)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/auth/login?useCookies=true", creds)).EnsureSuccessStatusCode();
        return client;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_db); } catch (IOException) { /* best effort */ }
    }
}

public sealed class FakeProbe : IProbe
{
    public Queue<ProbeOutcome> Next { get; } = new();
    public Task<ProbeOutcome> RunAsync(UptimeMonitor monitor, CancellationToken ct) =>
        Task.FromResult(Next.Count > 0 ? Next.Dequeue() : new Healthy(200, 42));
}

public sealed class RecordingEvents : IMonitorEvents
{
    public List<(string Owner, MonitorUpdate Update)> Published { get; } = [];
    public Task PublishAsync(string ownerId, MonitorUpdate update, CancellationToken ct)
    {
        lock (Published) Published.Add((ownerId, update));
        return Task.CompletedTask;
    }
}

public class ApiTests(PulseBoardFactory factory) : IClassFixture<PulseBoardFactory>
{
    private static object NewMonitor(string name = "Example", string url = "https://example.com") =>
        new { name, url, intervalSeconds = 60, timeoutSeconds = 5, isPublic = true };

    [Fact]
    public async Task Anonymous_requests_get_401()
    {
        var res = await factory.CreateClient().GetAsync("/api/monitors");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Create_then_list_returns_the_monitor()
    {
        var client = await factory.SignedInClientAsync("create@test.dev");

        var created = await client.PostAsJsonAsync("/api/monitors", NewMonitor("Docs"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.NotNull(created.Headers.Location);

        var list = await client.GetFromJsonAsync<List<MonitorSummary>>("/api/monitors");
        var m = Assert.Single(list!);
        Assert.Equal("Docs", m.Name);
        Assert.Equal("Pending", m.Status);
    }

    [Theory]
    [InlineData("Get", "GET")]
    [InlineData("Head", "HEAD")]
    public async Task Create_accepts_the_method_as_the_dashboard_sends_it(string sent, string expected)
    {
        var client = await factory.SignedInClientAsync($"method-{sent}@test.dev");

        // Same shape as submitForm in wwwroot/js/app.js: the method is a string.
        var res = await client.PostAsJsonAsync("/api/monitors", new
        {
            name = "Method", url = "https://example.com", method = sent,
            intervalSeconds = 60, timeoutSeconds = 10, expectedStatus = (int?)null, isPublic = true,
        });

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var m = await res.Content.ReadFromJsonAsync<MonitorSummary>();
        Assert.Equal(expected, m!.Method);
    }

    [Fact]
    public async Task Invalid_payload_returns_validation_problem()
    {
        var client = await factory.SignedInClientAsync("invalid@test.dev");

        var res = await client.PostAsJsonAsync("/api/monitors", new { name = "", url = "not a url", intervalSeconds = 5 });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var problem = await res.Content.ReadFromJsonAsync<HttpValidationProblemDetails>();
        Assert.Contains("Name", problem!.Errors.Keys);
        Assert.Contains("IntervalSeconds", problem.Errors.Keys);
    }

    [Fact]
    public async Task Non_http_urls_are_rejected_by_the_domain()
    {
        var client = await factory.SignedInClientAsync("ftp@test.dev");
        var res = await client.PostAsJsonAsync("/api/monitors", NewMonitor(url: "ftp://example.com/file"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Users_cannot_see_or_change_each_others_monitors()
    {
        var alice = await factory.SignedInClientAsync("alice@test.dev");
        var bob = await factory.SignedInClientAsync("bob@test.dev");
        var created = await (await alice.PostAsJsonAsync("/api/monitors", NewMonitor("Alice API"))).Content
            .ReadFromJsonAsync<MonitorSummary>();

        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/monitors/{created!.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/monitors/{created.Id}")).StatusCode);
        Assert.Empty((await bob.GetFromJsonAsync<List<MonitorSummary>>("/api/monitors"))!);
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync($"/api/monitors/{created.Id}")).StatusCode);
    }

    [Fact]
    public async Task Two_failed_probes_open_an_incident_and_a_healthy_one_resolves_it()
    {
        var client = await factory.SignedInClientAsync("incident@test.dev");
        var monitor = await (await client.PostAsJsonAsync("/api/monitors", NewMonitor("Checkout"))).Content
            .ReadFromJsonAsync<MonitorSummary>();
        var scheduler = factory.Services.GetRequiredService<MonitorScheduler>();

        factory.Probe.Next.Enqueue(new Unhealthy(503, 90, "HTTP 503"));
        factory.Probe.Next.Enqueue(new Unhealthy(503, 95, "HTTP 503"));
        factory.Probe.Next.Enqueue(new Healthy(200, 40));

        var first = await scheduler.ProbeAndRecordAsync(monitor!.Id, CancellationToken.None);
        var second = await scheduler.ProbeAndRecordAsync(monitor.Id, CancellationToken.None);
        var third = await scheduler.ProbeAndRecordAsync(monitor.Id, CancellationToken.None);

        Assert.Null(first!.Event);
        Assert.Equal("incident.opened", second!.Event);
        Assert.Equal("Down", second.Status);
        Assert.Equal("incident.resolved", third!.Event);
        Assert.Equal("Up", third.Status);

        var detail = await client.GetFromJsonAsync<MonitorDetail>($"/api/monitors/{monitor.Id}");
        var incident = Assert.Single(detail!.Incidents);
        Assert.NotNull(incident.ResolvedAt);
        Assert.Equal(3, detail.Monitor.Recent.Count);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ownerId = (await db.Monitors.SingleAsync(m => m.Id == monitor.Id)).OwnerId;
        Assert.Contains(factory.Events.Published, p => p.Owner == ownerId && p.Update.Event == "incident.opened");
    }

    [Fact]
    public async Task Public_status_page_shows_only_public_monitors()
    {
        var client = await factory.SignedInClientAsync("status@test.dev");
        await client.PostAsJsonAsync("/api/monitors", NewMonitor("Public API"));
        await client.PostAsJsonAsync("/api/monitors",
            new { name = "Internal admin", url = "https://example.com/admin", intervalSeconds = 60, timeoutSeconds = 5, isPublic = false });
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PutAsJsonAsync("/api/me/status-page", new { slug = "acme-status", title = "Acme" })).StatusCode);

        var status = await factory.CreateClient().GetFromJsonAsync<PublicStatus>("/api/status/acme-status");

        Assert.Equal("Acme", status!.Title);
        Assert.Equal("Public API", Assert.Single(status.Monitors).Name);
        Assert.Equal(30, status.Monitors[0].Days.Count);
    }

    [Fact]
    public async Task Unknown_status_page_is_404()
    {
        var res = await factory.CreateClient().GetAsync("/api/status/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Health_endpoint_reports_healthy()
    {
        var res = await factory.CreateClient().GetStringAsync("/health");
        Assert.Equal("Healthy", res);
    }

    [Fact]
    public async Task Session_for_a_deleted_user_gets_401_not_500()
    {
        var client = await factory.SignedInClientAsync("ghost@test.dev");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Users.Where(u => u.Email == "ghost@test.dev").ExecuteDeleteAsync();
        }

        var res = await client.GetAsync("/api/me");

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }
}
