using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PulseBoard.Domain;
using Microsoft.Extensions.Options;
using PulseBoard.Infrastructure.Data;
using PulseBoard.Infrastructure.Notifications;

namespace PulseBoard.Web.Endpoints;

public static class ApiEndpoints
{
    public const int MonitorLimit = 20;

    public static void MapPulseBoardApi(this WebApplication app)
    {
        var auth = app.MapGroup("/api/auth").WithTags("Auth").RequireRateLimiting("auth");
        auth.MapIdentityApi<AppUser>();
        auth.MapPost("/logout", async (SignInManager<AppUser> signIn) =>
        {
            await signIn.SignOutAsync();
            return TypedResults.NoContent();
        }).RequireAuthorization();

        var api = app.MapGroup("/api").RequireAuthorization().WithTags("Monitors");

        api.MapGet("/me", GetMe);
        api.MapPut("/me/status-page", UpdateStatusPage);
        api.MapGet("/me/notifications", GetNotifications);
        api.MapPut("/me/notifications", UpdateNotifications);
        api.MapPost("/me/notifications/test", SendTestEmail).RequireRateLimiting("test-email");

        var monitors = api.MapGroup("/monitors");
        monitors.MapGet("/", ListMonitors);
        monitors.MapGet("/{id:guid}", GetMonitor);
        monitors.MapPost("/", CreateMonitor);
        monitors.MapPut("/{id:guid}", UpdateMonitor);
        monitors.MapPost("/{id:guid}/pause", (Guid id, ClaimsPrincipal u, AppDbContext db, TimeProvider c, CancellationToken ct) =>
            Mutate(id, u, db, c, (m, _) => m.Pause(), ct));
        monitors.MapPost("/{id:guid}/resume", (Guid id, ClaimsPrincipal u, AppDbContext db, TimeProvider c, CancellationToken ct) =>
            Mutate(id, u, db, c, (m, now) => m.Resume(now), ct));
        monitors.MapPost("/{id:guid}/check", (Guid id, ClaimsPrincipal u, AppDbContext db, TimeProvider c, CancellationToken ct) =>
            Mutate(id, u, db, c, (m, now) => m.CheckNow(now), ct));
        monitors.MapDelete("/{id:guid}", DeleteMonitor);

        app.MapGet("/api/status/{slug}", GetPublicStatus).WithTags("Public").AllowAnonymous()
            .CacheOutput(p => p.Expire(TimeSpan.FromSeconds(15)).SetVaryByRouteValue("slug"));
    }

    private static string UserId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("No user id claim");

    private static IQueryable<UptimeMonitor> Owned(AppDbContext db, ClaimsPrincipal user)
    {
        var id = UserId(user);
        return db.Monitors.Where(m => m.OwnerId == id);
    }

    private static async Task<Ok<MeResponse>> GetMe(ClaimsPrincipal user, UserManager<AppUser> users, AppDbContext db,
        HttpContext http, CancellationToken ct)
    {
        var me = await users.GetUserAsync(user) ?? throw new UserGoneException();
        if (string.IsNullOrEmpty(me.StatusSlug))
        {
            // Lazily give every account a status page slug: "<name>-<random>"
            var local = new string(me.Email!.Split('@')[0].ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(20).ToArray());
            me.StatusSlug = $"{(local.Length > 1 ? local : "status")}-{Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()[..3])}";
            await users.UpdateAsync(me);
        }
        var count = await Owned(db, user).CountAsync(ct);
        var url = $"{http.Request.Scheme}://{http.Request.Host}/status/{me.StatusSlug}";
        return TypedResults.Ok(new MeResponse(me.Email!, me.StatusSlug, me.StatusTitle, url, count, MonitorLimit));
    }

    private static async Task<Results<NoContent, Conflict<ProblemDetails>>> UpdateStatusPage(StatusPageRequest req,
        ClaimsPrincipal user, UserManager<AppUser> users, AppDbContext db, CancellationToken ct)
    {
        var me = await users.GetUserAsync(user) ?? throw new UserGoneException();
        if (await db.Users.AnyAsync(u => u.StatusSlug == req.Slug && u.Id != me.Id, ct))
            return TypedResults.Conflict(new ProblemDetails { Title = "That status page address is taken." });
        me.StatusSlug = req.Slug;
        me.StatusTitle = string.IsNullOrWhiteSpace(req.Title) ? null : req.Title.Trim();
        await users.UpdateAsync(me);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<NotificationSettings>> GetNotifications(ClaimsPrincipal user, UserManager<AppUser> users,
        IOptions<EmailOptions> email)
    {
        var me = await users.GetUserAsync(user) ?? throw new UserGoneException();
        return TypedResults.Ok(new NotificationSettings(me.NotifyByEmail, me.NotificationEmail, me.Email!, email.Value.Mode.ToString()));
    }

    private static async Task<Ok<NotificationSettings>> UpdateNotifications(NotificationSettingsRequest req, ClaimsPrincipal user,
        UserManager<AppUser> users, IOptions<EmailOptions> email)
    {
        var me = await users.GetUserAsync(user) ?? throw new UserGoneException();
        me.NotifyByEmail = req.EmailEnabled;
        me.NotificationEmail = string.IsNullOrWhiteSpace(req.Email) || req.Email.Trim().Equals(me.Email, StringComparison.OrdinalIgnoreCase)
            ? null : req.Email.Trim();
        await users.UpdateAsync(me);
        return TypedResults.Ok(new NotificationSettings(me.NotifyByEmail, me.NotificationEmail, me.Email!, email.Value.Mode.ToString()));
    }

    private static async Task<Results<Accepted, Conflict<ProblemDetails>>> SendTestEmail(ClaimsPrincipal user,
        UserManager<AppUser> users, AppDbContext db, TimeProvider clock, IOptions<EmailOptions> email, CancellationToken ct)
    {
        var me = await users.GetUserAsync(user) ?? throw new UserGoneException();
        if (IncidentEmails.Recipient(me) is not { } to)
            return TypedResults.Conflict(new ProblemDetails { Title = "Turn on email alerts first." });
        IncidentEmails.EnqueueTest(db, to, clock.GetUtcNow(), email.Value.PublicUrl);
        await db.SaveChangesAsync(ct);
        return TypedResults.Accepted((string?)null);
    }

    private static async Task<Ok<List<MonitorSummary>>> ListMonitors(ClaimsPrincipal user, AppDbContext db,
        TimeProvider clock, CancellationToken ct) =>
        TypedResults.Ok(await Stats.SummariesAsync(db, Owned(db, user), clock.GetUtcNow(), ct));

    private static async Task<Results<Ok<MonitorDetail>, NotFound>> GetMonitor(Guid id, ClaimsPrincipal user,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var m = await Owned(db, user).AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return m is null ? TypedResults.NotFound() : TypedResults.Ok(await Stats.DetailAsync(db, m, clock.GetUtcNow(), ct));
    }

    private static async Task<Results<Created<MonitorSummary>, ValidationProblem, Conflict<ProblemDetails>>> CreateMonitor(
        MonitorRequest req, ClaimsPrincipal user, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        if (await Owned(db, user).CountAsync(ct) >= MonitorLimit)
            return TypedResults.Conflict(new ProblemDetails { Title = $"You can have up to {MonitorLimit} monitors." });

        UptimeMonitor monitor;
        try
        {
            monitor = new UptimeMonitor(UserId(user), req.Name, new Uri(req.Url), req.Method, req.IntervalSeconds,
                req.TimeoutSeconds, req.ExpectedStatus, req.IsPublic, clock.GetUtcNow());
        }
        catch (ArgumentException ex) { return Invalid(ex); }

        db.Monitors.Add(monitor);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/monitors/{monitor.Id}", Stats.ToSummary(monitor));
    }

    private static async Task<Results<Ok<MonitorSummary>, NotFound, ValidationProblem>> UpdateMonitor(Guid id,
        MonitorRequest req, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var m = await Owned(db, user).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (m is null) return TypedResults.NotFound();
        try
        {
            m.Update(req.Name, new Uri(req.Url), req.Method, req.IntervalSeconds, req.TimeoutSeconds, req.ExpectedStatus, req.IsPublic);
        }
        catch (ArgumentException ex) { return Invalid(ex); }
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(Stats.ToSummary(m));
    }

    private static async Task<Results<Ok<MonitorSummary>, NotFound>> Mutate(Guid id, ClaimsPrincipal user, AppDbContext db,
        TimeProvider clock, Action<UptimeMonitor, DateTimeOffset> change, CancellationToken ct)
    {
        var m = await Owned(db, user).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (m is null) return TypedResults.NotFound();
        change(m, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(Stats.ToSummary(m));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteMonitor(Guid id, ClaimsPrincipal user, AppDbContext db,
        CancellationToken ct)
    {
        var deleted = await Owned(db, user).Where(m => m.Id == id).ExecuteDeleteAsync(ct);
        return deleted == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
    }

    private static async Task<Results<Ok<PublicStatus>, NotFound>> GetPublicStatus(string slug, AppDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        var owner = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.StatusSlug == slug, ct);
        return owner is null ? TypedResults.NotFound() : TypedResults.Ok(await Stats.PublicAsync(db, owner, clock.GetUtcNow(), ct));
    }

    private static ValidationProblem Invalid(ArgumentException ex) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]>
        {
            [ex.ParamName ?? "request"] = [ex.Message.Split(" (Parameter")[0]],
        });
}
