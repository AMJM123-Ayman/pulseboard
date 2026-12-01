using System.ComponentModel.DataAnnotations;
using PulseBoard.Domain;

namespace PulseBoard.Web.Endpoints;

/// <summary>Create/update payload. Validated automatically by Minimal API validation (AddValidation).</summary>
public sealed record MonitorRequest(
    [property: Required, StringLength(80, MinimumLength = 1)] string Name,
    [property: Required, Url, StringLength(2048)] string Url,
    ProbeMethod Method = ProbeMethod.Get,
    [property: Range(UptimeMonitor.MinIntervalSeconds, UptimeMonitor.MaxIntervalSeconds)] int IntervalSeconds = 60,
    [property: Range(1, 30)] int TimeoutSeconds = 10,
    [property: Range(100, 599)] int? ExpectedStatus = null,
    bool IsPublic = true);

public sealed record CheckPoint(DateTimeOffset At, bool Ok, int Ms);

public sealed record MonitorSummary(
    Guid Id, string Name, string Url, string Method, int IntervalSeconds, int TimeoutSeconds, int? ExpectedStatus,
    bool IsPublic, string Status, int? LastLatencyMs, DateTimeOffset? LastCheckedAt,
    double? Uptime24h, int? AvgLatency24h, IReadOnlyList<CheckPoint> Recent);

public sealed record IncidentDto(Guid Id, DateTimeOffset StartedAt, DateTimeOffset? ResolvedAt, string Cause, int DurationSeconds);

public sealed record LatencyBucket(DateTimeOffset At, int? AvgMs, int? P95Ms, int Checks, int Failures);

public sealed record MonitorDetail(
    MonitorSummary Monitor, double? Uptime7d, double? Uptime30d,
    IReadOnlyList<LatencyBucket> Latency24h, IReadOnlyList<IncidentDto> Incidents);

public sealed record MeResponse(string Email, string StatusSlug, string? StatusTitle, string StatusUrl, int MonitorCount, int MonitorLimit);

public sealed record StatusPageRequest(
    [property: Required, RegularExpression("^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])$")] string Slug,
    [property: StringLength(80)] string? Title);

public sealed record DayBar(DateOnly Day, double? Uptime);

public sealed record PublicMonitor(string Name, string Status, double? Uptime30d, IReadOnlyList<DayBar> Days);

public sealed record PublicStatus(
    string Title, string Overall, DateTimeOffset GeneratedAt,
    IReadOnlyList<PublicMonitor> Monitors, IReadOnlyList<PublicIncident> Incidents);

public sealed record PublicIncident(string Monitor, DateTimeOffset StartedAt, DateTimeOffset? ResolvedAt, string Cause);

public sealed record NotificationSettings(bool EmailEnabled, string? Email, string AccountEmail, string DeliveryMode);

public sealed record NotificationSettingsRequest(
    bool EmailEnabled,
    [property: EmailAddress, StringLength(256)] string? Email);
