# PulseBoard

**Uptime monitoring and public status pages, built with .NET 11.**

PulseBoard checks your sites and APIs on a schedule, opens an incident after two failed checks in a row,
resolves it when the service recovers, and streams every result to your dashboard in real time over SignalR.
Each account gets a public status page with 30 days of history.

![Dashboard](docs/dashboard.png)

| Monitor detail | Public status page |
|---|---|
| ![Monitor detail](docs/monitor-detail.png) | ![Status page](docs/status-page.png) |

## Features

- **Scheduled probes** — a background scheduler finds due monitors and feeds a bounded `Channel<T>`; a pool of workers probes them in parallel with per-monitor timeouts.
- **Incident lifecycle** — two consecutive failures open an incident (no paging on one blip); the next healthy check resolves it.
- **Email alerts** — an email when an incident opens and when it resolves, to the account address or a custom on-call address, with a one-click test email.
- **Real time** — every probe result is pushed to the owner's dashboard with SignalR; incidents raise a toast as they open and close.
- **Charts** — last 40 checks per monitor, 24-hour response time (avg + p95 in 30-minute buckets), 7- and 30-day uptime.
- **Public status page** — `/status/{slug}` with 30 daily uptime bars per service and recent incidents; only monitors marked public appear.
- **Multi-tenant** — every query is scoped to the signed-in user; other users' monitors return 404.

## Engineering highlights

| Area | How |
|---|---|
| Domain | Rich `UptimeMonitor` aggregate. **C# 15 union types** (`ProbeOutcome = Healthy \| Unhealthy`, `Transition = NoChange \| IncidentOpened \| IncidentResolved`) with exhaustive `switch` — adding a case breaks the build where it isn't handled. |
| API | ASP.NET Core **Minimal APIs** with `TypedResults`, built-in **validation** (`AddValidation`), **RFC 9457 ProblemDetails**, **OpenAPI** at `/openapi/v1.json`. |
| Auth | **ASP.NET Core Identity** API endpoints with an HttpOnly, `SameSite=Strict` cookie; lockout; length-based password policy; **rate-limited** auth endpoints. |
| Security | Probes run through a custom `SocketsHttpHandler.ConnectCallback` that **blocks private, loopback, link-local and cloud-metadata addresses after DNS resolution** — monitors can't be used for SSRF, including via DNS rebinding. |
| Data | **EF Core 11** with **migrations** (applied on start-up), SQLite by default, **PostgreSQL** with one setting. Indexes on the scheduler's hot query and on `(MonitorId, CheckedAt)`. Hourly retention job prunes old checks with `ExecuteDeleteAsync`. |
| Email alerts | **Transactional outbox**: the alert row is written in the same `SaveChanges` as the incident, so an alert is never lost on a crash and never sent for an incident that didn't save. A dispatcher drains it with **exponential backoff** (30 s, 1 m, 2 m…, 5 attempts). **MailKit** SMTP in production, `.eml` files in a pickup folder in development. |
| Background work | `BackgroundService` + `PeriodicTimer` + `TimeProvider` (testable time), in-flight de-duplication, graceful shutdown. |
| Observability | **OpenTelemetry** traces and metrics (ASP.NET Core, HttpClient, runtime, custom `pulseboard.probes` counter and latency histogram); OTLP export when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Health check at `/health`. |
| Front end | Framework-free HTML/CSS/ES modules: hand-drawn SVG charts, SignalR client, keyboard shortcuts (`N` new monitor, `Esc` close), reduced-motion support. |
| Tests | **45 tests** with xUnit: domain rules, SSRF address checks, email backoff, and API integration tests through `WebApplicationFactory` (auth, validation, tenant isolation, incident lifecycle, alert emails and retries, status page). |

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
  PulseBoard.Domain/          entities, union types, incident rules — no framework dependencies
  PulseBoard.Infrastructure/  EF Core DbContext, HTTP probe, scheduler, retention
  PulseBoard.Web/             Minimal APIs, Identity, SignalR, OpenTelemetry, static UI (wwwroot)
tests/
  PulseBoard.Tests/           unit + integration tests
```

## Run it

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/AMJM123-Ayman/pulseboard.git
cd pulseboard
dotnet run --project src/PulseBoard.Web --launch-profile http
```

Open <http://localhost:5140>. In Development the app seeds a demo account (`demo@pulseboard.test` / `demo-password-123`, set in `appsettings.Development.json`) with five monitors — GitHub, GitHub API, the .NET site, the npm registry and a built-in **flaky endpoint that is down 3 minutes in every 10**, so you can watch incidents open and resolve live. Alert emails for the demo account are written to `src/PulseBoard.Web/mail-outbox/` as `.eml` files you can open in any mail client. The first 30 days of history for the public sites are generated sample data; everything after start-up is real.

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
| `Email:Host`, `Port`, `Username`, `Password`, `UseStartTls` | — | SMTP server; keep the password in user secrets or an environment variable |
| `Email:FromAddress`, `Email:PublicUrl` | | sender address and base URL for links in emails |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | — | enables OTLP export |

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

## Roadmap

- PostgreSQL migrations (SQLite uses migrations today; PostgreSQL creates the schema on start-up)
- More notification channels: Slack and webhooks
- Multi-region probes and keyword/JSON assertions
- Aspire AppHost for local orchestration with PostgreSQL

## License

MIT © Ayman Ashraf Jaber
