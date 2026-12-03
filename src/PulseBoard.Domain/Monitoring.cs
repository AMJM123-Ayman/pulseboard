namespace PulseBoard.Domain;

public enum MonitorStatus { Pending, Up, Down, Paused }

public enum ProbeMethod { Get, Head }

/// <summary>The result of one probe against a monitored URL.</summary>
public sealed record Healthy(int StatusCode, int LatencyMs);

/// <summary>A failed probe: bad status code, timeout, DNS or connection error.</summary>
public sealed record Unhealthy(int? StatusCode, int LatencyMs, string Reason);

/// <summary>C# 15 union: a probe is either healthy or unhealthy, and callers have to handle both.</summary>
public union ProbeOutcome(Healthy, Unhealthy);

/// <summary>What changed on the monitor after recording a probe.</summary>
public sealed record NoChange;
public sealed record IncidentOpened(Incident Incident);
public sealed record IncidentResolved(Incident Incident);
public union Transition(NoChange, IncidentOpened, IncidentResolved);

public sealed class UptimeMonitor
{
    public const int MinIntervalSeconds = 30;
    public const int MaxIntervalSeconds = 3600;

    /// <summary>Failures in a row before an incident opens, so one blip doesn't page anyone.</summary>
    public const int FailureThreshold = 2;

    private UptimeMonitor() { } // EF Core

    public UptimeMonitor(string ownerId, string name, Uri url, ProbeMethod method, int intervalSeconds,
        int timeoutSeconds, int? expectedStatus, bool isPublic, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7(now);
        OwnerId = ownerId;
        CreatedAt = now;
        Update(name, url, method, intervalSeconds, timeoutSeconds, expectedStatus, isPublic);
        Status = MonitorStatus.Pending;
        NextCheckAt = now;
    }

    public Guid Id { get; private set; }
    public string OwnerId { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Url { get; private set; } = "";
    public ProbeMethod Method { get; private set; }
    public int IntervalSeconds { get; private set; }
    public int TimeoutSeconds { get; private set; }
    public int? ExpectedStatus { get; private set; }
    public bool IsPublic { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public MonitorStatus Status { get; private set; }
    public DateTimeOffset NextCheckAt { get; private set; }
    public DateTimeOffset? LastCheckedAt { get; private set; }
    public int? LastLatencyMs { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    public Guid? OpenIncidentId { get; private set; }

    public void Update(string name, Uri url, ProbeMethod method, int intervalSeconds, int timeoutSeconds,
        int? expectedStatus, bool isPublic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only absolute http(s) URLs can be monitored.", nameof(url));
        ArgumentOutOfRangeException.ThrowIfLessThan(intervalSeconds, MinIntervalSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(intervalSeconds, MaxIntervalSeconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeoutSeconds, Math.Min(30, intervalSeconds));

        Name = name.Trim();
        Url = url.ToString();
        Method = method;
        IntervalSeconds = intervalSeconds;
        TimeoutSeconds = timeoutSeconds;
        ExpectedStatus = expectedStatus;
        IsPublic = isPublic;
    }

    public void Pause()
    {
        Status = MonitorStatus.Paused;
    }

    /// <summary>Moves the next check forward to now; the scheduler picks it up on its next poll.</summary>
    public void CheckNow(DateTimeOffset now)
    {
        if (Status != MonitorStatus.Paused) NextCheckAt = now;
    }

    public void Resume(DateTimeOffset now)
    {
        if (Status != MonitorStatus.Paused) return;
        Status = MonitorStatus.Pending;
        ConsecutiveFailures = 0;
        NextCheckAt = now;
    }

    /// <summary>
    /// Applies a probe result: updates state, schedules the next check and opens or resolves an incident.
    /// The returned <see cref="Transition"/> tells the caller what to persist and broadcast.
    /// </summary>
    public Transition Record(ProbeOutcome outcome, DateTimeOffset at, Incident? openIncident)
    {
        LastCheckedAt = at;
        NextCheckAt = at.AddSeconds(IntervalSeconds);

        // Exhaustive over the union: adding a case to ProbeOutcome breaks the build here.
        return outcome switch
        {
            Healthy h => OnHealthy(h, at, openIncident),
            Unhealthy u => OnUnhealthy(u, at),
        };
    }

    private Transition OnHealthy(Healthy h, DateTimeOffset at, Incident? openIncident)
    {
        LastLatencyMs = h.LatencyMs;
        ConsecutiveFailures = 0;
        Status = MonitorStatus.Up;
        if (openIncident is null) return new NoChange();

        openIncident.Resolve(at);
        OpenIncidentId = null;
        return new IncidentResolved(openIncident);
    }

    private Transition OnUnhealthy(Unhealthy u, DateTimeOffset at)
    {
        LastLatencyMs = u.LatencyMs;
        ConsecutiveFailures++;
        if (ConsecutiveFailures < FailureThreshold)
            return new NoChange(); // keep the previous status until the failure is confirmed

        Status = MonitorStatus.Down;
        if (OpenIncidentId is not null) return new NoChange();

        var incident = new Incident(Id, at, u.Reason);
        OpenIncidentId = incident.Id;
        return new IncidentOpened(incident);
    }

    public bool IsHealthyStatus(int statusCode) =>
        ExpectedStatus is { } expected ? statusCode == expected : statusCode is >= 200 and < 400;
}

public sealed class CheckResult
{
    private CheckResult() { }

    public CheckResult(Guid monitorId, DateTimeOffset checkedAt, ProbeOutcome outcome)
    {
        MonitorId = monitorId;
        CheckedAt = checkedAt;
        (Success, StatusCode, LatencyMs, Error) = outcome switch
        {
            Healthy h => (true, (int?)h.StatusCode, h.LatencyMs, (string?)null),
            Unhealthy u => (false, u.StatusCode, u.LatencyMs, u.Reason),
        };
    }

    public long Id { get; private set; }
    public Guid MonitorId { get; private set; }
    public DateTimeOffset CheckedAt { get; private set; }
    public bool Success { get; private set; }
    public int? StatusCode { get; private set; }
    public int LatencyMs { get; private set; }
    public string? Error { get; private set; }
}

public sealed class Incident
{
    private Incident() { }

    public Incident(Guid monitorId, DateTimeOffset startedAt, string cause)
    {
        Id = Guid.CreateVersion7(startedAt);
        MonitorId = monitorId;
        StartedAt = startedAt;
        Cause = cause.Length > 300 ? cause[..300] : cause;
    }

    public Guid Id { get; private set; }
    public Guid MonitorId { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }
    public string Cause { get; private set; } = "";

    public bool IsOpen => ResolvedAt is null;

    public TimeSpan Duration(DateTimeOffset now) => (ResolvedAt ?? now) - StartedAt;

    public void Resolve(DateTimeOffset at) => ResolvedAt ??= at;
}
