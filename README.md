# Limit Order Matching Engine

[![Build and test](https://github.com/emirhngzpnr/limit-order-matching-engine/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/emirhngzpnr/limit-order-matching-engine/actions/workflows/ci.yml)

A C#/.NET limit-order matching engine built to explore price-time priority, data structures, serialized command processing, SQL-backed recovery, idempotency and performance measurement. ASP.NET Core exposes the engine through a controller-based API; Prometheus and Grafana provide local runtime monitoring.

This is a learning and portfolio project. It implements one logical order book and a persistent command journal; it does not connect to a real exchange or manage customer funds.

## Implemented behavior

- Buy orders match the lowest eligible sell price; sell orders match the highest eligible buy price. Equal-price orders execute in FIFO order.
- Trades execute at the resting order's price. An incoming order can fill partially or consume multiple resting orders across price levels.
- Unfilled quantities remain in the book. Cancellation removes only the remaining quantity; completed trades are preserved in submission results.
- POST retries with the same idempotency key and payload return the original result. A different payload with the same key produces HTTP 409.
- A bounded channel serializes submissions, cancellations and snapshot queries. Concurrent HTTP callers share one consumer for this book.
- SQL stores ordered commands and keyed submission results. Startup replays commands before readiness becomes available, completing missing keyed results during recovery.
- Durable versioned checkpoints preserve complete resting state and FIFO; recovery restores a valid checkpoint and replays its journal suffix, with full-replay fallback.
- SQL-backed startup acquires exclusive session ownership before recovery. API and Worker contend for the same journal lock; only one can start.
- Cooperative shutdown closes admission and drains accepted requests. SQL/recovery failures that make state uncertain stop further processing.

Prices and quantities are positive `int` values. Prices currently use an application-defined integer unit; currency conversion, tick sizes, decimal scaling and instrument metadata are not implemented.

## Architecture

```mermaid
flowchart TD
    Client[HTTP client / Swagger] --> Controller[API controllers]
    Controller --> Engine[OrderEngine]
    Engine --> Queue[Bounded Channel: one consumer]
    Queue --> Processor[OrderCommandProcessor]
    Processor --> Journal[(SQL command journal and results)]
    Processor --> Book[In-memory OrderBook]
    Journal --> Recovery[Startup replay]
    Recovery --> Book
    Engine --> Ownership[Exclusive SQL session ownership]
    Ownership --> Recovery
    Host[EngineHostedService] --> Engine
```

`EngineHostedService` owns the engine lifecycle and DbContext. It waits for recovery before publishing a ready engine. Controllers obtain that engine and submit requests through its queue; they do not mutate the book or write SQL directly.

For a new keyed submission, the consumer validates immutable order values, checks for a previously recorded command, validates the new order against the active book, appends it to SQL, applies it to the in-memory book, and persists the result before returning it. A valid retry returns the saved result before active-ID validation, without applying the order again. Expected validation failures append nothing and leave the engine usable. Unexpected storage/application failures still require recovery. The journal and result are separate writes; recovery handles a recorded submission whose result is missing. See [poison-command prevention and corrupt-history diagnosis](docs/poison-command-prevention.md).

The channel's single consumer is a concurrency boundary, not a dedicated OS thread. Continuations can run on different thread-pool threads. `OrderBook` itself is not independently thread-safe: access it through the engine. SQL session ownership enforces one cooperating engine per journal, including API/Worker contention. The ownership session also writes the journal; reconnect cannot resume a stale book. See [ownership guarantees, shutdown and operational limits](docs/sql-journal-ownership.md).

### Data structures

| Structure | Purpose and trade-off |
| --- | --- |
| `SortedDictionary<int, PriceLevel>` per side | Keeps prices ordered: buys descending, sells ascending. Selecting the best level avoids sorting all orders for every match; tree operations and enumeration still have costs. |
| `LinkedList<RestingOrder>` per price | FIFO within a price level; a known node can be removed without scanning the queue. Nodes add allocations and pointer overhead. |
| `Dictionary<Guid, LinkedListNode<RestingOrder>>` | Expected constant-time ID lookup for cancellation. Removing an empty price level also requires tree maintenance. |
| `OrderSnapshot` | Separates returned remaining-quantity values from mutable internal resting orders. API snapshots are limited to at most 100 orders per side. |

### Projects

| Project | Responsibility |
| --- | --- |
| `MatchEngine` | Orders, trades, order book, command/result models and replay rules; no EF Core dependency. |
| `MatchEngine.Persistence` | EF Core SQL Server mapping, migrations, command/result storage, recovery and persistence metrics. |
| `MatchEngine.Runtime` | Bounded request queue, single-consumer processing, engine admission/shutdown and runtime metrics. |
| `MatchEngine.Api` | Controllers, request validation, ProblemDetails, hosting, health endpoints, Swagger and metrics export. |
| `MatchEngine.Worker` | Alternative worker host for the engine; not required to run the API. |
| `MatchEngine.Tests` | Core, queue, SQL, recovery, idempotency, hosting and API tests. |
| `MatchEngine.CrashProbe` | Test-only child executable for controlled persistence boundaries and forced-process recovery checks. It is not an API or deployment component. |
| `MatchEngine.Benchmarks` | BenchmarkDotNet scenarios for the in-memory core, without HTTP or SQL. |

## Run locally on Windows

Prerequisites: a compatible .NET SDK targeting .NET 10, SQL Server or SQL Server Express LocalDB, and EF CLI 10.0.15. Docker Desktop with Linux containers is optional for monitoring and k6. Commands below use PowerShell from the repository root.

```powershell
git clone https://github.com/emirhngzpnr/limit-order-matching-engine.git
cd limit-order-matching-engine
dotnet restore MatchEngine.slnx
dotnet build MatchEngine.slnx -c Release --no-restore
```

Install EF tooling once if it is not installed:

```powershell
dotnet tool install --global dotnet-ef --version 10.0.15
```

If it is already installed, use `dotnet tool update --global dotnet-ef --version 10.0.15` instead.

For a separate local demo instance, create LocalDB once:

```powershell
sqllocaldb create MatchEngineDemo -s
```

On later sessions, use `sqllocaldb start MatchEngineDemo` to start the existing instance. Set this variable in the terminal that will run migrations and the API:

```powershell
$env:MATCHENGINE_SQL_CONNECTION = 'Server=(localdb)\MatchEngineDemo;Database=MatchEngineDemo;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;'
dotnet ef database update --project MatchEngine.Persistence --startup-project MatchEngine.Persistence --configuration Release --no-build
dotnet run -c Release --no-build --project MatchEngine.Api --launch-profile http
```

The example uses Windows authentication and contains no password. For another SQL instance, supply your own connection string through the environment rather than tracked configuration. Environment variables set this way last for the current terminal; new terminals need their own configuration. `TrustServerCertificate=True` here is a local development setting.

Startup replays the journal; it does not automatically apply migrations. Run the migration command before the first API start or after schema changes. Existing orders are restored on later starts.

- Swagger: <http://localhost:5171/swagger>
- Readiness: <http://localhost:5171/health/ready>
- Liveness: <http://localhost:5171/health/live>
- Metrics: <http://localhost:5171/metrics>

### Try a partial fill

With the API running, use another PowerShell terminal. On a fresh demo book, this produces one trade of 2 at 100 and leaves 3 on the sell side:

```powershell
$baseUrl = 'http://localhost:5171'
$sell = Invoke-RestMethod "$baseUrl/orders" -Method Post -ContentType 'application/json' `
    -Headers @{ 'Idempotency-Key' = [Guid]::NewGuid().ToString() } `
    -Body '{"quantity":5,"limitPrice":100,"side":"Sell"}'

$buyKey = [Guid]::NewGuid().ToString()
$buy = Invoke-RestMethod "$baseUrl/orders" -Method Post -ContentType 'application/json' `
    -Headers @{ 'Idempotency-Key' = $buyKey } `
    -Body '{"quantity":2,"limitPrice":100,"side":"Buy"}'

$buy | ConvertTo-Json -Depth 5
Invoke-RestMethod "$baseUrl/order-book?limit=10" | ConvertTo-Json -Depth 5

# Retry returns the original buy result; it must not consume another 2.
Invoke-RestMethod "$baseUrl/orders" -Method Post -ContentType 'application/json' `
    -Headers @{ 'Idempotency-Key' = $buyKey } `
    -Body '{"quantity":2,"limitPrice":100,"side":"Buy"}'

# Cancel the sale's remaining 3.
Invoke-RestMethod "$baseUrl/orders/$($sell.orderId)" -Method Delete
```

Use Ctrl+C in the API terminal to request cooperative shutdown. Do not delete the database to restart the engine; preserving it is what allows replay.

### Queue admission and shutdown policy

The channel defaults to 1,000 buffered slots and one consumer. When full, at most 100 callers may reserve an admission-wait slot. Any further caller is rejected immediately without starting a timer or another channel write. A caller with a wait slot has up to the configured admission budget (default 250 ms) to enter the channel. If admission times out, the channel write itself is cancelled: that request is rejected and must not enter later. POST, DELETE and book-query endpoints return 503 ProblemDetails with `Retry-After: 1` for either overload reason. The header suggests waiting one second before retrying; it does not guarantee capacity will then be available.

`EngineQueue:Capacity`, `EngineQueue:MaxPendingAdmissions` and `EngineQueue:AdmissionTimeout` in `MatchEngine.Api/appsettings.json` configure the API engine. Use the same keys with `__` instead of `:` for environment overrides. Both counts and the duration must be positive, and the duration must fit a .NET timer. Defaults are starting configuration values, not measured capacity recommendations. Direct/Worker runtime callers use the same defaults unless supplied explicitly; the API configuration section is not installed in the Worker host.

Only writing to the channel has this budget. Once admitted, a request waits for normal processing even if its queue wait or SQL work takes longer than 250 ms. Timer/thread scheduling can also delay the rejection response; this is not an end-to-end latency guarantee. A free-slot fast path avoids allocating an admission timer.

Admission-wait slots are shared across submit, cancel and snapshot calls on one engine. Atomic reservations keep simultaneous callers within the wait limit; reservations are released as soon as a write succeeds, times out or fails, rather than after order execution. The free-slot path bypasses the wait reservation. Requests are not prioritized by endpoint or user.

With the default settings, the stages hold up to one request in processing, 1,000 buffered requests and 100 reserved admission waits. This does not cap all HTTP connections, request parsing, response serialization, transient rejection allocations or total process memory. There is no HTTP rate limiter or client-disconnect admission cancellation. Admission rejections never reach the consumer, so they do not increment existing processed-request counters or waiting/processing histograms. The separate `matchengine.requests.admission.rejected` counter and logs distinguish `waiter_limit` from `timeout`, with bounded request-type/reason labels.

The Host's `ApplicationStopping` signal marks the engine unavailable and closes the channel writer before the web server waits for active HTTP requests. Explicit hosted-service stop also initiates this closure. Requests that never entered the channel are rejected (order endpoints map the closed channel to 503); accepted requests continue in order. Acceptance into the channel is not proof of SQL persistence or completion.

The API configures the Generic Host's shared shutdown budget through `EngineHost:ShutdownTimeout` in `MatchEngine.Api/appsettings.json` (default `00:00:30`, must be positive). This budget is shared with other hosted services, including web-server shutdown; it is not an extra 30 seconds reserved for the engine. `EngineHost__ShutdownTimeout` can override it through the environment.

If the Host cancels its shutdown token, `EngineHostedService.StopAsync` stops waiting and logs that completion is uncertain. It does not cancel a financial command midway or dispose the owned DbContext while the consumer still uses it. One shared drain/cleanup task continues while the process remains alive; repeated stop calls join that task, and cleanup disposes the context once. This is cooperative waiting, not an OS process-kill deadline or a guarantee that every accepted request will finish before process exit. The Worker host is a separate host implementation; this API-specific configuration is not installed there.

Only recorded commands can be replayed. An accepted request lost before SQL append needs a client retry. For an uncertain POST outcome, reuse the original idempotency key and payload; a new key would represent another order. Do not start another engine against the journal while the old owner is still running.

## API summary

| Endpoint | Behavior |
| --- | --- |
| `POST /orders` | Positive quantity/price and `Buy`/`Sell`; required non-empty GUID `Idempotency-Key` header. Returns 200 with order ID and trades, 400 for invalid input, 409 for key/payload conflict. |
| `DELETE /orders/{orderId}` | Cancels a waiting remainder. Returns 204 when cancelled, 404 when no waiting order exists. |
| `GET /order-book?limit=10` | Returns both sides in price/FIFO order; limit is per side, defaults to 50 and accepts 1–100. |
| `GET /health/live` | Application liveness. |
| `GET /health/ready` | 200 only when the engine is available; otherwise 503. |
| `GET /metrics` | Prometheus-format runtime/persistence metrics. |

Order endpoints also report engine unavailability as 503 and unexpected failures through ProblemDetails. Admission-timeout 503 responses include `Retry-After: 1`; shutdown/unavailability 503 responses do not currently include that header. A rejected retry does not negate an earlier request with the same key: preserve the key and payload whenever the original outcome is uncertain. Swagger is enabled in Development. There is currently no authentication, authorization or per-user order ownership enforcement.

## Validation and measurement

```powershell
# Same terminal must have the SQL environment variable configured.
dotnet test MatchEngine.Tests -c Release
```

SQL tests need permission to create/drop their isolated databases. Some original tests use the configured base schema, so use a development/test database and apply migrations first. See [test instructions and shutdown coverage](MatchEngine.Tests/README.md).

[GitHub Actions](.github/workflows/ci.yml) builds the solution and runs the full suite against disposable SQL LocalDB on pushes to `main` and pull requests. CI creates its own environment and needs no personal SQL credentials. Benchmark and load-test timing is deliberately separate from functional CI checks.

- [Core benchmarks and workload definitions](MatchEngine.Benchmarks/README.md)
- [Sorted-price-level comparison, including regressions](MatchEngine.Benchmarks/Baselines/sorted-price-levels/README.md)
- [Local Prometheus/Grafana setup](monitoring/README.md)
- [API snapshot/write load tests](loadtests/README.md)
- [Controlled admission-overload observation](loadtests/Reports/admission-overload-2026-12-11/README.md)
- [SQL latency diagnostic and unresolved intermittent pause](loadtests/Reports/sql-execution-diagnostic-2026-12-10/README.md)

Benchmark cycles often include reinsertion to keep book size constant; they are not isolated single-order timings. Core nanosecond measurements exclude persistence, queueing and HTTP. API load tests run on a shared development machine and do not establish production capacity or a latency guarantee. Allocations remain; this is not a zero-allocation implementation.

## Current limits and next milestones

Recovery uses durable checkpoints and journal suffix replay, with full replay when no checkpoint is usable. API/Worker checkpoint cadence is configured through `EngineCheckpoint:EveryCommands` (default 1000; 0 disables new checkpoints). Apply the new migration before starting against an existing database. Journal/checkpoint retention, compaction and bounded startup time are not implemented. The limited API snapshot remains a read model. See [checkpoint safety, migration and measured costs](docs/durable-checkpoints.md). The SQL journal is application-level persistence, not a custom file-based WAL implementation.

Clean shutdown/restart is integration-tested, including a capacity waiter rejected during shutdown and cancellation of the Host's wait while SQL is paused. Separate-process tests also kill the engine after command append and immediately before submission-result persistence, then start a fresh process to verify repair and retry safety. These selected boundaries do not simulate power loss, a SQL Server crash, interruption during a database commit, or HTTP delivery failures. The API respects the Host's cancellation token for waiting, but does not enforce a hard deadline on the engine's underlying SQL work or the OS process. Intermittent multi-second API delays observed in earlier load tests have not been conclusively explained or fixed.

Potential follow-up work, outside the current documented scope:

1. Extend fault coverage to uncertain commits, failure during recovery and HTTP response-loss windows.
2. Longer overload workloads and evidence-based tuning of admission limits; the recorded short overload probe uses deliberately reduced limits.
3. Workload-specific recovery/cadence tuning beyond the documented checkpoint measurements; retention requires a separate design.
4. Instrument definitions and tick-size rules before adding multiple books, accounts or risk checks.

Those items require their own requirements and tests. Multi-writer matching, replication/failover, balances, settlement, market orders and production deployment are not implemented. Exclusive SQL journal ownership prevents concurrent cooperating owners; it does not provide automatic failover.

Observability: [metric inventory](docs/observability-inventory.md),
[tail-latency diagnostic workflow](docs/tail-latency-diagnostics.md).
