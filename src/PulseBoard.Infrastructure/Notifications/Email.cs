using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace PulseBoard.Infrastructure.Notifications;

public enum EmailMode { Disabled, Pickup, Smtp }

public sealed class EmailOptions
{
    /// <summary>Disabled: emails stay queued. Pickup: written as .eml files (local dev). Smtp: sent for real.</summary>
    public EmailMode Mode { get; set; } = EmailMode.Disabled;
    public string FromAddress { get; set; } = "alerts@pulseboard.local";
    public string FromName { get; set; } = "PulseBoard";
    public string PickupDirectory { get; set; } = "mail-outbox";

    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool UseStartTls { get; set; } = true;
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Base URL used for links inside emails.</summary>
    public string PublicUrl { get; set; } = "http://localhost:5140";
    public int MaxAttempts { get; set; } = 5;
}

/// <summary>
/// Transactional outbox row. Written in the same SaveChanges as the incident, so an email is never
/// lost if the process dies, and never sent for an incident that failed to save.
/// </summary>
public sealed class OutboxEmail
{
    private OutboxEmail() { }

    public OutboxEmail(string kind, string to, string subject, string html, string text, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7(now);
        Kind = kind;
        To = to;
        Subject = subject;
        Html = html;
        Text = text;
        CreatedAt = now;
        NextAttemptAt = now;
    }

    public Guid Id { get; private set; }
    public string Kind { get; private set; } = "";
    public string To { get; private set; } = "";
    public string Subject { get; private set; } = "";
    public string Html { get; private set; } = "";
    public string Text { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public DateTimeOffset? SentAt { get; private set; }
    public int Attempts { get; private set; }
    public string? LastError { get; private set; }

    public void MarkSent(DateTimeOffset at)
    {
        SentAt = at;
        Attempts++;
        LastError = null;
    }

    /// <summary>Exponential backoff: 30s, 1m, 2m, 4m… until <paramref name="maxAttempts"/> is reached.</summary>
    public void MarkFailed(string error, DateTimeOffset at, int maxAttempts)
    {
        Attempts++;
        LastError = error.Length > 500 ? error[..500] : error;
        NextAttemptAt = Attempts >= maxAttempts ? DateTimeOffset.MaxValue : at.AddSeconds(30 * Math.Pow(2, Attempts - 1));
    }
}

public interface IEmailSender
{
    Task SendAsync(OutboxEmail email, CancellationToken ct);
}

internal static class Mime
{
    public static MimeMessage Build(OutboxEmail email, EmailOptions o)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(o.FromName, o.FromAddress));
        message.To.Add(MailboxAddress.Parse(email.To));
        message.Subject = email.Subject;
        message.MessageId = $"{email.Id}@pulseboard";
        message.Body = new BodyBuilder { HtmlBody = email.Html, TextBody = email.Text }.ToMessageBody();
        return message;
    }
}

public sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(OutboxEmail email, CancellationToken ct)
    {
        var o = options.Value;
        using var client = new SmtpClient();
        await client.ConnectAsync(o.Host, o.Port, o.UseStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto, ct);
        if (!string.IsNullOrEmpty(o.Username))
            await client.AuthenticateAsync(o.Username, o.Password ?? "", ct);
        await client.SendAsync(new MailKit.SendRequest(Mime.Build(email, o)), ct); // MailKit 5 send API
        await client.DisconnectAsync(quit: true, ct);
    }
}

/// <summary>Writes each email as an .eml file you can open in any mail client. For local development.</summary>
public sealed class PickupDirectoryEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(OutboxEmail email, CancellationToken ct)
    {
        var o = options.Value;
        Directory.CreateDirectory(o.PickupDirectory);
        var path = Path.Combine(o.PickupDirectory, $"{email.CreatedAt:yyyyMMdd-HHmmss}-{email.Kind}-{email.Id:N}.eml");
        await Mime.Build(email, o).WriteToAsync(path, ct);
    }
}
