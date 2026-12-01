using Microsoft.EntityFrameworkCore;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Data;

namespace PulseBoard.Web.Endpoints;

/// <summary>Read-side queries: uptime percentages, latency buckets and daily bars.</summary>
internal static class Stats
{
    private sealed record Row(Guid MonitorId, DateTimeOffset CheckedAt, bool Success, int LatencyMs);

    public static async Task<List<MonitorSummary>> SummariesAsync(AppDbContext db, IQueryable<UptimeMonitor> monitors,
        DateTimeOffset now, CancellationToken ct)
    {
        var list = await monitors.AsNoTracking().OrderBy(m => m.CreatedAt).ToListAsync(ct);
        var ids = list.Select(m => m.Id).ToList();
        var since = now.AddHours(-24);

        var rows = await db.Checks.AsNoTracking()
            .Where(c => ids.Contains(c.MonitorId) && c.CheckedAt >= since)
            .Select(c => new Row(c.MonitorId, c.CheckedAt, c.Success, c.LatencyMs))
            .ToListAsync(ct);
        var byMonitor = rows.ToLookup(r => r.MonitorId);

        return list.Select(m =>
        {
            var r = byMonitor[m.Id].OrderBy(x => x.CheckedAt).ToList();
            var ok = r.Where(x => x.Success).ToList();
            return ToSummary(m,
                r.Count == 0 ? null : Math.Round(100.0 * ok.Count / r.Count, 2),
                ok.Count == 0 ? null : (int)ok.Average(x => x.LatencyMs),
                r.TakeLast(40).Select(x => new CheckPoint(x.CheckedAt, x.Success, x.LatencyMs)).ToList());
        }).ToList();
    }

    public static MonitorSummary ToSummary(UptimeMonitor m, double? uptime = null, int? avg = null,
        IReadOnlyList<CheckPoint>? recent = null) =>
        new(m.Id, m.Name, m.Url, m.Method.ToString().ToUpperInvariant(), m.IntervalSeconds, m.TimeoutSeconds,
            m.ExpectedStatus, m.IsPublic, m.Status.ToString(), m.LastLatencyMs, m.LastCheckedAt, uptime, avg, recent ?? []);

    public static async Task<MonitorDetail> DetailAsync(AppDbContext db, UptimeMonitor m, DateTimeOffset now, CancellationToken ct)
    {
        var since30 = now.AddDays(-30);
        var rows = await db.Checks.AsNoTracking()
            .Where(c => c.MonitorId == m.Id && c.CheckedAt >= since30)
            .Select(c => new Row(c.MonitorId, c.CheckedAt, c.Success, c.LatencyMs))
            .ToListAsync(ct);

        double? Uptime(IEnumerable<Row> rs)
        {
            var l = rs.ToList();
            return l.Count == 0 ? null : Math.Round(100.0 * l.Count(x => x.Success) / l.Count, 3);
        }

        var day = rows.Where(r => r.CheckedAt >= now.AddHours(-24)).OrderBy(r => r.CheckedAt).ToList();
        var buckets = Enumerable.Range(0, 48).Select(i =>
        {
            var from = now.AddHours(-24).AddMinutes(30 * i);
            var inBucket = day.Where(r => r.CheckedAt >= from && r.CheckedAt < from.AddMinutes(30)).ToList();
            var ok = inBucket.Where(r => r.Success).Select(r => r.LatencyMs).Order().ToList();
            return new LatencyBucket(from,
                ok.Count == 0 ? null : (int)ok.Average(),
                ok.Count == 0 ? null : ok[(int)Math.Ceiling(ok.Count * 0.95) - 1],
                inBucket.Count, inBucket.Count(r => !r.Success));
        }).ToList();

        var incidents = await db.Incidents.AsNoTracking()
            .Where(i => i.MonitorId == m.Id)
            .OrderByDescending(i => i.StartedAt)
            .Take(10)
            .ToListAsync(ct);

        var recent = day.TakeLast(40).Select(x => new CheckPoint(x.CheckedAt, x.Success, x.LatencyMs)).ToList();
        var okDay = day.Where(r => r.Success).ToList();
        var summary = ToSummary(m, Uptime(day), okDay.Count == 0 ? null : (int)okDay.Average(r => r.LatencyMs), recent);

        return new MonitorDetail(summary,
            Uptime(rows.Where(r => r.CheckedAt >= now.AddDays(-7))),
            Uptime(rows),
            buckets,
            incidents.Select(i => new IncidentDto(i.Id, i.StartedAt, i.ResolvedAt, i.Cause, (int)i.Duration(now).TotalSeconds)).ToList());
    }

    public static async Task<PublicStatus> PublicAsync(AppDbContext db, AppUser owner, DateTimeOffset now, CancellationToken ct)
    {
        var monitors = await db.Monitors.AsNoTracking()
            .Where(m => m.OwnerId == owner.Id && m.IsPublic)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);
        var ids = monitors.Select(m => m.Id).ToList();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var since = new DateTimeOffset(today.AddDays(-29).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var rows = await db.Checks.AsNoTracking()
            .Where(c => ids.Contains(c.MonitorId) && c.CheckedAt >= since)
            .Select(c => new { c.MonitorId, c.CheckedAt, c.Success })
            .ToListAsync(ct);
        var byMonitor = rows.ToLookup(r => r.MonitorId);

        var list = monitors.Select(m =>
        {
            var mine = byMonitor[m.Id].ToList();
            var byDay = mine.ToLookup(r => DateOnly.FromDateTime(r.CheckedAt.UtcDateTime));
            var days = Enumerable.Range(0, 30).Select(i =>
            {
                var d = today.AddDays(i - 29);
                var l = byDay[d].ToList();
                return new DayBar(d, l.Count == 0 ? null : Math.Round(100.0 * l.Count(x => x.Success) / l.Count, 2));
            }).ToList();
            return new PublicMonitor(m.Name, m.Status.ToString(),
                mine.Count == 0 ? null : Math.Round(100.0 * mine.Count(x => x.Success) / mine.Count, 2), days);
        }).ToList();

        var incidents = await db.Incidents.AsNoTracking()
            .Where(i => ids.Contains(i.MonitorId) && i.StartedAt >= now.AddDays(-14))
            .OrderByDescending(i => i.StartedAt)
            .Take(10)
            .ToListAsync(ct);
        var names = monitors.ToDictionary(m => m.Id, m => m.Name);

        var down = list.Count(m => m.Status == nameof(MonitorStatus.Down));
        var overall = down == 0 ? "operational" : down == list.Count ? "major_outage" : "partial_outage";

        return new PublicStatus(owner.StatusTitle ?? "Service status", overall, now, list,
            incidents.Select(i => new PublicIncident(names[i.MonitorId], i.StartedAt, i.ResolvedAt, i.Cause)).ToList());
    }
}
