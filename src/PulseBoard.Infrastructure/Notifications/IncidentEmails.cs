using System.Net;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Data;

namespace PulseBoard.Infrastructure.Notifications;

/// <summary>Builds incident and test emails (HTML + plain text) and adds them to the outbox.</summary>
public static class IncidentEmails
{
    public const string Opened = "incident-opened";
    public const string Resolved = "incident-resolved";
    public const string Test = "test";

    public static string? Recipient(AppUser user) =>
        user.NotifyByEmail ? (string.IsNullOrWhiteSpace(user.NotificationEmail) ? user.Email : user.NotificationEmail) : null;

    /// <summary>Adds an email to the context; the caller's SaveChanges commits it with the incident.</summary>
    public static OutboxEmail? Enqueue(AppDbContext db, AppUser owner, UptimeMonitor monitor, Incident incident,
        bool opened, DateTimeOffset now, string publicUrl)
    {
        if (Recipient(owner) is not { } to) return null;

        var dashboard = $"{publicUrl.TrimEnd('/')}/app";
        string subject, headline, body, color;
        if (opened)
        {
            subject = $"[Down] {monitor.Name} — {incident.Cause}";
            headline = $"{monitor.Name} is down";
            body = $"PulseBoard opened an incident after {UptimeMonitor.FailureThreshold} failed checks in a row.";
            color = "#F2555A";
        }
        else
        {
            subject = $"[Resolved] {monitor.Name} is back up after {Humanize(incident.Duration(now))}";
            headline = $"{monitor.Name} is back up";
            body = $"The incident is resolved. It lasted {Humanize(incident.Duration(now))}.";
            color = "#3DD68C";
        }

        var rows = new (string Label, string Value)[]
        {
            ("URL", monitor.Url),
            ("Cause", incident.Cause),
            ("Started", incident.StartedAt.ToString("u")),
            ("Resolved", incident.ResolvedAt?.ToString("u") ?? "—"),
        };

        var email = new OutboxEmail(opened ? Opened : Resolved, to, subject,
            Html(headline, body, color, rows, dashboard), Text(headline, body, rows, dashboard), now);
        db.OutboxEmails.Add(email);
        return email;
    }

    public static OutboxEmail EnqueueTest(AppDbContext db, string to, DateTimeOffset now, string publicUrl)
    {
        var email = new OutboxEmail(Test, to, "PulseBoard test email",
            Html("Email alerts are working", "You'll get an email like this when a monitor goes down and when it recovers.",
                "#6D4AFF", [], $"{publicUrl.TrimEnd('/')}/app"),
            "Email alerts are working.\n\nYou'll get an email like this when a monitor goes down and when it recovers.",
            now);
        db.OutboxEmails.Add(email);
        return email;
    }

    private static string Humanize(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{(int)t.TotalSeconds}s"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes}m"
        : $"{(int)t.TotalHours}h {t.Minutes}m";

    private static string Text(string headline, string body, (string Label, string Value)[] rows, string link) =>
        $"{headline}\n\n{body}\n\n{string.Join("\n", rows.Select(r => $"{r.Label}: {r.Value}"))}\n\nOpen your dashboard: {link}\n";

    private static string Html(string headline, string body, string color, (string Label, string Value)[] rows, string link)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var table = string.Concat(rows.Select(r =>
            $"""<tr><td style="padding:6px 0;color:#8A8F98;font-size:13px;width:90px">{E(r.Label)}</td><td style="padding:6px 0;font-size:13px;color:#EDEDEF;font-family:Consolas,monospace;word-break:break-all">{E(r.Value)}</td></tr>"""));
        return $"""
            <!doctype html>
            <html><body style="margin:0;background:#0A0A0B;font-family:Segoe UI,Helvetica,Arial,sans-serif">
              <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#0A0A0B;padding:32px 16px">
                <tr><td align="center">
                  <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:520px;background:#111113;border:1px solid #232326;border-radius:12px">
                    <tr><td style="padding:24px 28px;border-bottom:1px solid #232326;color:#EDEDEF;font-weight:600;font-size:15px">
                      <span style="display:inline-block;width:10px;height:10px;border-radius:50%;background:{color};margin-right:8px"></span>PulseBoard
                    </td></tr>
                    <tr><td style="padding:28px">
                      <h1 style="margin:0 0 8px;font-size:22px;color:#EDEDEF;font-weight:600">{E(headline)}</h1>
                      <p style="margin:0 0 20px;font-size:15px;line-height:1.6;color:#8A8F98">{E(body)}</p>
                      <table role="presentation" width="100%" cellpadding="0" cellspacing="0">{table}</table>
                      <a href="{E(link)}" style="display:inline-block;margin-top:24px;padding:11px 18px;border-radius:8px;background:#EDEDEF;color:#0A0A0B;font-size:14px;font-weight:600;text-decoration:none">Open dashboard</a>
                    </td></tr>
                  </table>
                  <p style="color:#62666D;font-size:12px;margin:16px 0 0">You get this because email alerts are on in PulseBoard.</p>
                </td></tr>
              </table>
            </body></html>
            """;
    }
}
