using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PulseBoard.Infrastructure.Data;

namespace PulseBoard.Infrastructure.Notifications;

/// <summary>Drains the email outbox every few seconds, retrying failures with exponential backoff.</summary>
public sealed partial class EmailDispatcher(
    IServiceScopeFactory scopes,
    IOptions<EmailOptions> options,
    TimeProvider clock,
    ILogger<EmailDispatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.Mode == EmailMode.Disabled) return; // emails stay queued until delivery is configured

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
        try
        {
            do
            {
                try { await ProcessDueAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { LogLoopFailed(ex); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    /// <summary>Sends every due email once. Returns how many were sent. Public so tests can drive it.</summary>
    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<IEmailSender>();
        var now = clock.GetUtcNow();

        var due = await db.OutboxEmails
            .Where(e => e.SentAt == null && e.NextAttemptAt <= now)
            .OrderBy(e => e.NextAttemptAt)
            .Take(20)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var email in due)
        {
            try
            {
                await sender.SendAsync(email, ct);
                email.MarkSent(clock.GetUtcNow());
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                email.MarkFailed(ex.Message, clock.GetUtcNow(), options.Value.MaxAttempts);
                LogSendFailed(ex, email.Id, email.Attempts);
            }
            await db.SaveChangesAsync(ct); // persist each result so a crash can't resend a delivered email
        }
        return sent;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Email dispatcher loop failed")]
    private partial void LogLoopFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending email {EmailId} failed (attempt {Attempt})")]
    private partial void LogSendFailed(Exception ex, Guid emailId, int attempt);
}
