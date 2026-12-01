using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Data;
using PulseBoard.Infrastructure.Notifications;
using PulseBoard.Infrastructure.Scheduling;
using PulseBoard.Web.Endpoints;

namespace PulseBoard.Tests;

public sealed class FakeEmailSender : IEmailSender
{
    public List<OutboxEmail> Sent { get; } = [];
    public bool Fail { get; set; }

    public Task SendAsync(OutboxEmail email, CancellationToken ct)
    {
        if (Fail) throw new InvalidOperationException("SMTP is down");
        lock (Sent) Sent.Add(email);
        return Task.CompletedTask;
    }
}

/// <summary>Own app instance (and database) so outbox assertions don't see other tests' emails.</summary>
public sealed class NotificationFactory : IDisposable
{
    public PulseBoardFactory App { get; } = new();
    public FakeEmailSender Email { get; } = new();

    public NotificationFactory()
    {
        App.ConfigureTestServices = s =>
        {
            s.RemoveAll<IEmailSender>();
            s.AddSingleton<IEmailSender>(Email);
        };
    }

    public void Dispose() => App.DisposeAsync().AsTask().GetAwaiter().GetResult();
}

public class NotificationTests(NotificationFactory f) : IClassFixture<NotificationFactory>
{
    private PulseBoardFactory App => f.App;

    private async Task<(HttpClient Client, MonitorSummary Monitor)> MonitorForAsync(string email)
    {
        var client = await App.SignedInClientAsync(email);
        var res = await client.PostAsJsonAsync("/api/monitors",
            new { name = "Checkout", url = "https://example.com", intervalSeconds = 60, timeoutSeconds = 5 });
        return (client, (await res.Content.ReadFromJsonAsync<MonitorSummary>())!);
    }

    private async Task FailTwiceThenRecoverAsync(Guid monitorId)
    {
        var scheduler = App.Services.GetRequiredService<MonitorScheduler>();
        App.Probe.Next.Enqueue(new Unhealthy(503, 90, "HTTP 503 Service Unavailable"));
        App.Probe.Next.Enqueue(new Unhealthy(503, 90, "HTTP 503 Service Unavailable"));
        App.Probe.Next.Enqueue(new Healthy(200, 40));
        for (var i = 0; i < 3; i++) await scheduler.ProbeAndRecordAsync(monitorId, CancellationToken.None);
    }

    private async Task<List<OutboxEmail>> OutboxForAsync(string to)
    {
        using var scope = App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.OutboxEmails.AsNoTracking().Where(e => e.To == to).OrderBy(e => e.CreatedAt).ToListAsync();
    }

    [Fact]
    public async Task Incident_open_and_resolve_each_queue_an_email_to_the_account_address()
    {
        var (_, monitor) = await MonitorForAsync("owner@test.dev");

        await FailTwiceThenRecoverAsync(monitor.Id);

        var emails = await OutboxForAsync("owner@test.dev");
        Assert.Collection(emails,
            e => { Assert.Equal(IncidentEmails.Opened, e.Kind); Assert.StartsWith("[Down] Checkout", e.Subject); Assert.Contains("HTTP 503", e.Html); },
            e => { Assert.Equal(IncidentEmails.Resolved, e.Kind); Assert.StartsWith("[Resolved] Checkout", e.Subject); });
        Assert.All(emails, e => Assert.Contains("Open your dashboard", e.Text));
    }

    [Fact]
    public async Task Alerts_go_to_the_custom_address_and_stop_when_turned_off()
    {
        var (client, monitor) = await MonitorForAsync("custom@test.dev");

        var put = await client.PutAsJsonAsync("/api/me/notifications", new { emailEnabled = true, email = "oncall@test.dev" });
        var settings = await put.Content.ReadFromJsonAsync<NotificationSettings>();
        Assert.Equal("oncall@test.dev", settings!.Email);

        await FailTwiceThenRecoverAsync(monitor.Id);
        Assert.Equal(2, (await OutboxForAsync("oncall@test.dev")).Count);
        Assert.Empty(await OutboxForAsync("custom@test.dev"));

        await client.PutAsJsonAsync("/api/me/notifications", new { emailEnabled = false, email = (string?)null });
        await FailTwiceThenRecoverAsync(monitor.Id);
        Assert.Equal(2, (await OutboxForAsync("oncall@test.dev")).Count);
    }

    [Fact]
    public async Task Invalid_alert_address_is_rejected()
    {
        var client = await App.SignedInClientAsync("badaddr@test.dev");
        var res = await client.PutAsJsonAsync("/api/me/notifications", new { emailEnabled = true, email = "not-an-email" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Test_email_is_queued_and_refused_when_alerts_are_off()
    {
        var client = await App.SignedInClientAsync("tester@test.dev");

        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync("/api/me/notifications/test", null)).StatusCode);
        Assert.Equal(IncidentEmails.Test, Assert.Single(await OutboxForAsync("tester@test.dev")).Kind);

        await client.PutAsJsonAsync("/api/me/notifications", new { emailEnabled = false, email = (string?)null });
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/me/notifications/test", null)).StatusCode);
    }

    [Fact]
    public async Task Dispatcher_sends_queued_emails_once_and_retries_failures_with_backoff()
    {
        var client = await App.SignedInClientAsync("dispatch@test.dev");
        var dispatcher = App.Services.GetRequiredService<EmailDispatcher>();
        await dispatcher.ProcessDueAsync(CancellationToken.None); // drain anything earlier tests queued

        f.Email.Fail = true;
        await client.PostAsync("/api/me/notifications/test", null);
        Assert.Equal(0, await dispatcher.ProcessDueAsync(CancellationToken.None));

        var failed = Assert.Single(await OutboxForAsync("dispatch@test.dev"));
        Assert.Equal(1, failed.Attempts);
        Assert.Equal("SMTP is down", failed.LastError);
        Assert.Null(failed.SentAt);
        Assert.True(failed.NextAttemptAt > failed.CreatedAt.AddSeconds(25)); // backed off, not retried immediately

        // Not due yet → not retried.
        f.Email.Fail = false;
        Assert.Equal(0, await dispatcher.ProcessDueAsync(CancellationToken.None));

        // Make it due and it goes out exactly once.
        using (var scope = App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.OutboxEmails.SingleAsync(e => e.Id == failed.Id);
            db.Entry(row).Property(e => e.NextAttemptAt).CurrentValue = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await dispatcher.ProcessDueAsync(CancellationToken.None));
        Assert.Equal(0, await dispatcher.ProcessDueAsync(CancellationToken.None));

        var sent = Assert.Single(await OutboxForAsync("dispatch@test.dev"));
        Assert.NotNull(sent.SentAt);
        Assert.Contains(f.Email.Sent, e => e.Id == sent.Id);
    }
}

public class OutboxEmailTests
{
    [Fact]
    public void Backoff_doubles_and_stops_after_max_attempts()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var email = new OutboxEmail("test", "a@b.dev", "s", "<p>h</p>", "t", t0);

        email.MarkFailed("x", t0, maxAttempts: 3);
        Assert.Equal(t0.AddSeconds(30), email.NextAttemptAt);
        email.MarkFailed("x", t0, maxAttempts: 3);
        Assert.Equal(t0.AddSeconds(60), email.NextAttemptAt);
        email.MarkFailed("x", t0, maxAttempts: 3);
        Assert.Equal(DateTimeOffset.MaxValue, email.NextAttemptAt);
        Assert.Equal(3, email.Attempts);
    }
}
