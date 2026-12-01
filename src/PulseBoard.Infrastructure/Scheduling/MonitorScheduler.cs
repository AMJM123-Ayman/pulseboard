using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Data;
using PulseBoard.Infrastructure.Notifications;
using PulseBoard.Infrastructure.Probing;

namespace PulseBoard.Infrastructure.Scheduling;

public sealed class SchedulerOptions
{
    public bool Enabled { get; set; } = true;
    public int Workers { get; set; } = 8;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public int CheckRetentionDays { get; set; } = 30;
}

/// <summary>A probe finished — pushed to the owner's dashboard in real time.</summary>
public sealed record MonitorUpdate(
    Guid MonitorId, string Status, int? LatencyMs, DateTimeOffset CheckedAt, bool Success,
    int? StatusCode, string? Error, string? Event);

public interface IMonitorEvents
{
    Task PublishAsync(string ownerId, MonitorUpdate update, CancellationToken ct);
}

/// <summary>
/// Producer/consumer scheduler: one loop finds monitors that are due and writes their ids to a bounded
/// channel; a fixed pool of workers probes them in parallel and records the outcome.
/// </summary>
public sealed partial class MonitorScheduler(
    IServiceScopeFactory scopes,
    IOptions<SchedulerOptions> options,
    IOptions<EmailOptions> email,
    TimeProvider clock,
    ILogger<MonitorScheduler> log,
    IMeterFactory meters) : BackgroundService
{
    private readonly Channel<Guid> _queue = Channel.CreateBounded<Guid>(new BoundedChannelOptions(1_000)
    {
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();
    private readonly Meter _meter = meters.Create("PulseBoard.Scheduler");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;

        var probes = _meter.CreateCounter<long>("pulseboard.probes", description: "Probes run");
        var latency = _meter.CreateHistogram<int>("pulseboard.probe.latency", unit: "ms");

        var workers = Enumerable.Range(0, Math.Max(1, options.Value.Workers))
            .Select(_ => Task.Run(() => WorkAsync(probes, latency, stoppingToken), stoppingToken))
            .ToArray();

        using var timer = new PeriodicTimer(options.Value.PollInterval, clock);
        try
        {
            do
            {
                try { await EnqueueDueAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { LogPollFailed(ex); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* shutting down */ }

        _queue.Writer.TryComplete();
        await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task EnqueueDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow();

        var due = await db.Monitors.AsNoTracking()
            .Where(m => m.Status != MonitorStatus.Paused && m.NextCheckAt <= now)
            .OrderBy(m => m.NextCheckAt)
            .Select(m => m.Id)
            .Take(200)
            .ToListAsync(ct);

        foreach (var id in due)
            if (_inFlight.TryAdd(id, 0))
                await _queue.Writer.WriteAsync(id, ct);
    }

    private async Task WorkAsync(Counter<long> probes, Histogram<int> latency, CancellationToken ct)
    {
        await foreach (var id in _queue.Reader.ReadAllAsync(ct))
        {
            try
            {
                var update = await ProbeAndRecordAsync(id, ct);
                if (update is null) continue;
                probes.Add(1, new KeyValuePair<string, object?>("success", update.Success));
                if (update.LatencyMs is { } ms) latency.Record(ms);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { LogProbeFailed(ex, id); }
            finally { _inFlight.TryRemove(id, out _); }
        }
    }

    /// <summary>Runs one probe and persists the result. Public so tests can drive it without timers.</summary>
    public async Task<MonitorUpdate?> ProbeAndRecordAsync(Guid monitorId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        var monitor = await db.Monitors.FirstOrDefaultAsync(m => m.Id == monitorId, ct);
        if (monitor is null || monitor.Status == MonitorStatus.Paused) return null;

        var outcome = await sp.GetRequiredService<IProbe>().RunAsync(monitor, ct);
        var at = clock.GetUtcNow();

        var open = monitor.OpenIncidentId is { } incidentId
            ? await db.Incidents.FirstOrDefaultAsync(i => i.Id == incidentId, ct)
            : null;

        var transition = monitor.Record(outcome, at, open);
        var check = new CheckResult(monitor.Id, at, outcome);
        db.Checks.Add(check);

        string? evt = transition switch
        {
            IncidentOpened o => Opened(db, o.Incident),
            IncidentResolved => "incident.resolved",
            NoChange => null,
        };

        // Queue the alert email in the same transaction as the incident (transactional outbox).
        var changed = transition switch
        {
            IncidentOpened o => (o.Incident, true),
            IncidentResolved r => (r.Incident, false),
            NoChange => ((Incident Incident, bool Opened)?)null,
        };
        if (changed is { } c && await db.Users.FirstOrDefaultAsync(u => u.Id == monitor.OwnerId, ct) is { } owner)
            IncidentEmails.Enqueue(db, owner, monitor, c.Incident, c.Opened, at, email.Value.PublicUrl);

        await db.SaveChangesAsync(ct);

        if (evt is not null) LogTransition(monitor.Name, evt);

        var update = new MonitorUpdate(monitor.Id, monitor.Status.ToString(), check.LatencyMs, at,
            check.Success, check.StatusCode, check.Error, evt);
        await sp.GetRequiredService<IMonitorEvents>().PublishAsync(monitor.OwnerId, update, ct);
        return update;

        static string Opened(AppDbContext db, Incident incident)
        {
            db.Incidents.Add(incident);
            return "incident.opened";
        }
    }

    public override void Dispose()
    {
        _meter.Dispose();
        base.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduler poll failed")]
    private partial void LogPollFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Probe failed for monitor {MonitorId}")]
    private partial void LogProbeFailed(Exception ex, Guid monitorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Monitor}: {Event}")]
    private partial void LogTransition(string monitor, string @event);
}

/// <summary>Deletes raw check results past the retention window once an hour.</summary>
public sealed class RetentionService(IServiceScopeFactory scopes, IOptions<SchedulerOptions> options, TimeProvider clock)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        try
        {
            do
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var cutoff = clock.GetUtcNow().AddDays(-options.Value.CheckRetentionDays);
                await db.Checks.Where(c => c.CheckedAt < cutoff).ExecuteDeleteAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }
}
