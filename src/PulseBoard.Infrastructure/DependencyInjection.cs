using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PulseBoard.Infrastructure.Data;
using PulseBoard.Infrastructure.Notifications;
using PulseBoard.Infrastructure.Probing;
using PulseBoard.Infrastructure.Scheduling;

namespace PulseBoard.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// Database (SQLite by default, PostgreSQL when Database:Provider = "Postgres"), the HTTP probe and the scheduler.
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        var provider = config["Database:Provider"] ?? "Sqlite";
        var cs = config.GetConnectionString("Default") ?? "Data Source=pulseboard.db";
        services.AddDbContext<AppDbContext>(o =>
        {
            if (provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase)) o.UseNpgsql(cs);
            else o.UseSqlite(cs);
        });

        services.AddSingleton(TimeProvider.System);
        services.Configure<ProbeOptions>(config.GetSection("Probe"));
        services.Configure<SchedulerOptions>(config.GetSection("Scheduler"));

        services.AddHttpClient<IProbe, HttpProbe>(HttpProbe.ClientName)
            .ConfigurePrimaryHttpMessageHandler(sp => HttpProbe.CreateHandler(sp.GetRequiredService<IOptions<ProbeOptions>>().Value))
            .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan); // per-monitor timeout is applied in HttpProbe

        services.AddSingleton<MonitorScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<MonitorScheduler>());
        services.AddHostedService<RetentionService>();

        // Email alerts: transactional outbox drained by a background dispatcher.
        services.Configure<EmailOptions>(config.GetSection("Email"));
        var mode = config.GetValue("Email:Mode", EmailMode.Disabled);
        if (mode == EmailMode.Smtp) services.AddTransient<IEmailSender, SmtpEmailSender>();
        else services.AddTransient<IEmailSender, PickupDirectoryEmailSender>();
        services.AddSingleton<EmailDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<EmailDispatcher>());
        return services;
    }
}
