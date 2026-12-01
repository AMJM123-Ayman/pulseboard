using System.Net;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Probing;

namespace PulseBoard.Tests;

public class UptimeMonitorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static UptimeMonitor NewMonitor(int? expected = null) =>
        new("user-1", "API", new Uri("https://example.com/health"), ProbeMethod.Get, 60, 10, expected, true, T0);

    private static readonly Unhealthy Fail = new(503, 120, "HTTP 503");
    private static readonly Healthy Ok = new(200, 80);

    [Fact]
    public void One_failure_does_not_open_an_incident()
    {
        var m = NewMonitor();
        m.Record(Ok, T0, null);

        var t = m.Record(Fail, T0.AddMinutes(1), null);

        Assert.True(t is NoChange);
        Assert.Equal(MonitorStatus.Up, m.Status);
        Assert.Null(m.OpenIncidentId);
    }

    [Fact]
    public void Second_failure_in_a_row_opens_an_incident_and_marks_down()
    {
        var m = NewMonitor();
        m.Record(Fail, T0, null);

        var t = m.Record(Fail, T0.AddMinutes(1), null);

        Assert.True(t is IncidentOpened);
        var opened = t is IncidentOpened o ? o : throw new InvalidOperationException();
        Assert.Equal(MonitorStatus.Down, m.Status);
        Assert.Equal(opened.Incident.Id, m.OpenIncidentId);
        Assert.Equal("HTTP 503", opened.Incident.Cause);
    }

    [Fact]
    public void Further_failures_do_not_open_a_second_incident()
    {
        var m = NewMonitor();
        m.Record(Fail, T0, null);
        m.Record(Fail, T0.AddMinutes(1), null);

        var t = m.Record(Fail, T0.AddMinutes(2), null);

        Assert.True(t is NoChange);
    }

    [Fact]
    public void Healthy_check_resolves_the_open_incident()
    {
        var m = NewMonitor();
        m.Record(Fail, T0, null);
        var incident = m.Record(Fail, T0.AddMinutes(1), null) is IncidentOpened o ? o.Incident : throw new InvalidOperationException();

        var t = m.Record(Ok, T0.AddMinutes(5), incident);

        Assert.True(t is IncidentResolved);
        Assert.Equal(T0.AddMinutes(5), incident.ResolvedAt);
        Assert.Equal(TimeSpan.FromMinutes(4), incident.Duration(T0.AddHours(1)));
        Assert.Equal(MonitorStatus.Up, m.Status);
        Assert.Null(m.OpenIncidentId);
    }

    [Fact]
    public void Record_schedules_the_next_check_one_interval_later()
    {
        var m = NewMonitor();
        m.Record(Ok, T0, null);
        Assert.Equal(T0.AddSeconds(60), m.NextCheckAt);
    }

    [Fact]
    public void Pause_and_resume_reset_the_failure_streak()
    {
        var m = NewMonitor();
        m.Record(Fail, T0, null);
        m.Pause();
        m.CheckNow(T0.AddMinutes(1));
        Assert.Equal(MonitorStatus.Paused, m.Status);

        m.Resume(T0.AddMinutes(2));

        Assert.Equal(MonitorStatus.Pending, m.Status);
        Assert.Equal(0, m.ConsecutiveFailures);
        Assert.Equal(T0.AddMinutes(2), m.NextCheckAt);
    }

    [Theory]
    [InlineData(null, 200, true)]
    [InlineData(null, 301, true)]
    [InlineData(null, 404, false)]
    [InlineData(204, 204, true)]
    [InlineData(204, 200, false)]
    public void Healthy_status_respects_the_expected_code(int? expected, int actual, bool healthy) =>
        Assert.Equal(healthy, NewMonitor(expected).IsHealthyStatus(actual));

    [Theory]
    [InlineData("ftp://example.com", 60)]
    [InlineData("https://example.com", 10)]
    [InlineData("https://example.com", 7200)]
    public void Invalid_settings_are_rejected(string url, int interval) =>
        Assert.ThrowsAny<ArgumentException>(() =>
            new UptimeMonitor("u", "x", new Uri(url), ProbeMethod.Get, interval, 5, null, true, T0));
}

public class SsrfGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.20.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")] // cloud metadata
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void Private_addresses_are_blocked(string ip) => Assert.True(HttpProbe.IsPrivate(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("140.82.112.3")]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("2606:4700:4700::1111")]
    public void Public_addresses_are_allowed(string ip) => Assert.False(HttpProbe.IsPrivate(IPAddress.Parse(ip)));
}
