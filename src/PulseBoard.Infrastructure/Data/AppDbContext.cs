using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using PulseBoard.Domain;
using PulseBoard.Infrastructure.Notifications;

namespace PulseBoard.Infrastructure.Data;

public sealed class AppUser : IdentityUser
{
    /// <summary>Public status page lives at /status/{StatusSlug}.</summary>
    public string? StatusSlug { get; set; }
    public string? StatusTitle { get; set; }

    /// <summary>Email alerts on incident open/resolve. On by default.</summary>
    public bool NotifyByEmail { get; set; } = true;
    /// <summary>Where alerts go; null means the account email.</summary>
    public string? NotificationEmail { get; set; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : IdentityDbContext<AppUser>(options)
{
    public DbSet<UptimeMonitor> Monitors => Set<UptimeMonitor>();
    public DbSet<CheckResult> Checks => Set<CheckResult>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<OutboxEmail> OutboxEmails => Set<OutboxEmail>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        var b = builder;

        b.Entity<AppUser>(u =>
        {
            u.Property(x => x.StatusSlug).HasMaxLength(40);
            u.Property(x => x.StatusTitle).HasMaxLength(80);
            u.HasIndex(x => x.StatusSlug).IsUnique();
            u.Property(x => x.NotificationEmail).HasMaxLength(256);
        });

        b.Entity<OutboxEmail>(e =>
        {
            e.ToTable("OutboxEmails");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasMaxLength(40);
            e.Property(x => x.To).HasMaxLength(256);
            e.Property(x => x.Subject).HasMaxLength(300);
            e.Property(x => x.LastError).HasMaxLength(500);
            e.HasIndex(x => new { x.SentAt, x.NextAttemptAt }); // the dispatcher's "what's due?" query
        });

        b.Entity<UptimeMonitor>(m =>
        {
            m.ToTable("Monitors");
            m.HasKey(x => x.Id);
            m.Property(x => x.OwnerId).HasMaxLength(450).IsRequired();
            m.Property(x => x.Name).HasMaxLength(80).IsRequired();
            m.Property(x => x.Url).HasMaxLength(2048).IsRequired();
            m.Property(x => x.Method).HasConversion<string>().HasMaxLength(8);
            m.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
            m.HasIndex(x => x.OwnerId);
            m.HasIndex(x => new { x.Status, x.NextCheckAt }); // the scheduler's "what's due?" query
            m.HasOne<AppUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CheckResult>(c =>
        {
            c.ToTable("Checks");
            c.HasKey(x => x.Id);
            c.Property(x => x.Error).HasMaxLength(300);
            c.HasIndex(x => new { x.MonitorId, x.CheckedAt });
            c.HasOne<UptimeMonitor>().WithMany().HasForeignKey(x => x.MonitorId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Incident>(i =>
        {
            i.ToTable("Incidents");
            i.HasKey(x => x.Id);
            i.Property(x => x.Cause).HasMaxLength(300);
            i.Ignore(x => x.IsOpen);
            i.HasIndex(x => new { x.MonitorId, x.StartedAt });
            i.HasOne<UptimeMonitor>().WithMany().HasForeignKey(x => x.MonitorId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // SQLite can't order or compare DateTimeOffset; store UTC ticks so queries translate on every provider.
        if (Database.IsSqlite())
            configurationBuilder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToUtcTicksConverter>();
    }
}

internal sealed class DateTimeOffsetToUtcTicksConverter()
    : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long>(
        v => v.UtcTicks,
        v => new DateTimeOffset(v, TimeSpan.Zero));
