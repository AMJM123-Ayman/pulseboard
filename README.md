# PulseBoard

Uptime monitoring and public status pages, built with .NET 11.

You add the sites and APIs you care about. PulseBoard checks them on a schedule, opens an incident after two failed checks in a row, closes it when the service is back, and pushes every result to your dashboard live over SignalR. Each account also gets a public status page with 30 days of history.

![Dashboard](docs/dashboard.png)

| Monitor detail | Public status page |
|---|---|
| ![Monitor detail](docs/monitor-detail.png) | ![Status page](docs/status-page.png) |

## Why I built it

Most "is it up?" tools are simple on the surface, but the details are where they go wrong: one slow response shouldn't wake anyone up, an alert shouldn't disappear because the app restarted at the wrong moment, and a feature that makes HTTP requests to user-supplied URLs is an easy way to expose your internal network. I wanted to build one that gets those details right and has tests for them.

## What it does

- Checks each monitor on its own interval with its own timeout. A scheduler finds monitors that are due and hands them to a pool of workers through a bounded `Channel<T>`.
- Opens an incident after two failures in a row, so a single blip doesn't page anyone. The next healthy check resolves it.
- Emails you when an incident opens and when it resolves, either to the account address or a separate on-call address. There's a button to send a test email.
- Shows each result on the dashboard as it happens, and pops a toast when an incident opens or closes.
- Charts the last 40 checks, response time over 24 hours (average and p95 in 30-minute buckets), and uptime over 7 and 30 days.
- Publishes a status page at `/status/{slug}` with daily uptime bars and recent incidents. Only monitors you mark as public show up there.
- Keeps accounts apart: every query is scoped to the signed-in user, and asking for someone else's monitor returns 404.

## The interesting parts

**Union types for the rules.** A probe result is `Healthy | Unhealthy` and a state change is `NoChange | IncidentOpened | IncidentResolved`, using C# 15 unions. The `switch` statements are exhaustive, so if I add a new case the build fails everywhere it isn't handled yet.

**SSRF guard.** Probes go through a custom `SocketsHttpHandler.ConnectCallback` that checks the IP address after DNS resolution and refuses private, loopback, link-local and cloud metadata addresses. Checking at connect time, instead of when the URL is saved, also covers DNS rebinding.

**Alerts that don't get lost.** The alert row is written in the same `SaveChanges` as the incident (a transactional outbox). If the app crashes, the alert is still there when it comes back, and an alert is never sent for an incident that didn't save. A dispatcher sends them with backoff: 30 s, 1 m, 2 m and so on, up to 5 attempts. MailKit sends over SMTP in production; in development the emails are written as `.eml` files.

**API and auth.** Minimal APIs with `TypedResults`, built-in validation, RFC 9457 ProblemDetails and an OpenAPI document. Sign-in uses the ASP.NET Core Identity endpoints with an HttpOnly, `SameSite=Strict` cookie, lockout, and rate limits on the auth endpoints.

**Data.** EF Core 11 with migrations, SQLite by default and PostgreSQL with one setting. There are indexes on the scheduler's main query and on `(MonitorId, CheckedAt)`, and an hourly job deletes old checks with `ExecuteDeleteAsync`.

**Background work and time.** `BackgroundService`, `PeriodicTimer` and `TimeProvider`, so tests can move the clock instead of waiting. A monitor that is already being checked isn't picked up again, and shutdown waits for in-flight probes.

**Observability.** OpenTelemetry traces and metrics, including a `pulseboard.probes` counter and a latency histogram. They're exported over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Health check at `/health`.

**Front end.** Plain HTML, CSS and ES modules. The charts are SVG drawn by hand, and there are a couple of keyboard shortcuts (`N` for a new monitor, `Esc` to close). It respects reduced motion.

**Tests.** 45 xUnit tests: the domain rules, the SSRF address checks, email backoff, and integration tests through `WebApplicationFactory` for auth, validation, tenant isolation, the incident lifecycle, alert emails and retries, and the status page.

## Architecture

```mermaid
flowchart LR
    subgraph Web["PulseBoard.Web"]
        API["Minimal APIs<br/>/api/monitors · /api/status"]
        Hub["SignalR hub<br/>/hubs/monitors"]
        UI["Static UI<br/>dashboard · status page"]
    end
    subgraph Infra["PulseBoard.Infrastructure"]
        Sched["MonitorScheduler<br/>BackgroundService"]
        Chan[["Channel&lt;Guid&gt;"]]
        Workers["N workers"]
        Probe["HttpProbe<br/>+ SSRF guard"]
        Db[("EF Core<br/>SQLite / PostgreSQL")]
        Outbox[["Email outbox"]]
        Dispatch["EmailDispatcher<br/>retry + backoff"]
    end
    Domain["PulseBoard.Domain<br/>UptimeMonitor · Incident · unions"]

    UI -->|fetch + cookie| API
    UI <-->|WebSocket| Hub
    API --> Db
    Sched -->|due monitors| Chan --> Workers --> Probe -->|HTTP| Internet((Internet))
    Workers -->|Record outcome| Domain
    Workers --> Db
    Workers -->|MonitorUpdate| Hub
    Workers -->|incident opened / resolved| Outbox --> Dispatch -->|SMTP| Inbox((Inbox))
```

```
src/
  PulseBoard.Domain/          entities, union types, incident rules (no framework code)
  PulseBoard.Infrastructure/  EF Core DbContext, HTTP probe, scheduler, retention
  PulseBoard.Web/             Minimal APIs, Identity, SignalR, OpenTelemetry, static UI (wwwroot)
tests/
  PulseBoard.Tests/           unit + integration tests
```

## Run it

You need the [.NET 11 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/AMJM123-Ayman/pulseboard.git
cd pulseboard
dotnet run --project src/PulseBoard.Web --launch-profile http
```

Open <http://localhost:5140>. In Development the app seeds a demo account (`demo@pulseboard.test` / `demo-password-123`, set in `appsettings.Development.json`) with five monitors: GitHub, the GitHub API, the .NET site, the npm registry and a built-in flaky endpoint that is down 3 minutes in every 10, so you can watch incidents open and resolve live. Alert emails for the demo account are written to `src/PulseBoard.Web/mail-outbox/` as `.eml` files you can open in any mail client. The first 30 days of history for the public sites are generated sample data; everything after start-up is real.

Run the tests:

```bash
dotnet test
```

### Configuration

| Setting | Default | Notes |
|---|---|---|
| `Database:Provider` | `Sqlite` | `Postgres` to use PostgreSQL |
| `ConnectionStrings:Default` | `Data Source=pulseboard.db` | |
| `Scheduler:Workers` | `8` | parallel probes |
| `Scheduler:CheckRetentionDays` | `30` | raw check history kept |
| `Probe:AllowPrivateNetworks` | `false` | `true` only in Development |
| `RateLimiting:AuthPerMinute` | `10` | per IP, for `/api/auth/*` |
| `Email:Mode` | `Disabled` | `Smtp` to send, `Pickup` to write `.eml` files (Development default) |
| `Email:Host`, `Port`, `Username`, `Password`, `UseStartTls` | | SMTP server; keep the password in user secrets or an environment variable |
| `Email:FromAddress`, `Email:PublicUrl` | | sender address and base URL for links in emails |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | | enables OTLP export |

## API

All endpoints except `/api/status/{slug}` and `/health` require a signed-in user.

| Method | Path | |
|---|---|---|
| `POST` | `/api/auth/register`, `/api/auth/login?useCookies=true` | Identity endpoints |
| `GET` | `/api/me` | account and status page URL |
| `PUT` | `/api/me/status-page` | change slug and title |
| `GET` / `PUT` | `/api/me/notifications` | email alert settings |
| `POST` | `/api/me/notifications/test` | queue a test email (3 per 10 minutes) |
| `GET` / `POST` | `/api/monitors` | list with 24h stats / create |
| `GET` / `PUT` / `DELETE` | `/api/monitors/{id}` | detail with latency buckets and incidents / update / delete |
| `POST` | `/api/monitors/{id}/pause` · `/resume` · `/check` | |
| `GET` | `/api/status/{slug}` | public status, output-cached 15 s |

The full contract is at `/openapi/v1.json`.

## Not done yet

- PostgreSQL migrations (SQLite uses migrations today; PostgreSQL creates the schema on start-up)
- More notification channels: Slack and webhooks
- Multi-region probes and keyword/JSON assertions
- Aspire AppHost for local orchestration with PostgreSQL

## License

MIT
