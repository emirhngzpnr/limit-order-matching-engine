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
    Host[EngineHostedService] --> Engine
    Host --> Recovery
```

`EngineHostedService` owns the engine lifecycle and DbContext. It waits for recovery before publishing a ready engine. Controllers obtain that engine and submit requests through its queue; they do not mutate the book or write SQL directly.

For a new keyed submission, the consumer checks for a previously recorded command, appends the new command to SQL, applies it to the in-memory book, and persists the result before returning it. A retry returns the saved result without applying the order again. If persistence fails after a command may have been recorded or applied, the engine requires recovery instead of continuing with uncertain state. The journal and result are separate writes; recovery handles a recorded submission whose result is missing.

The channel's single consumer is a concurrency boundary, not a dedicated OS thread. Continuations can run on different thread-pool threads. `OrderBook` itself is not independently thread-safe: access it through the engine. Run only one engine owner per journal; running API and Worker concurrently against the same journal is unsupported.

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

## API summary

| Endpoint | Behavior |
| --- | --- |
| `POST /orders` | Positive quantity/price and `Buy`/`Sell`; required non-empty GUID `Idempotency-Key` header. Returns 200 with order ID and trades, 400 for invalid input, 409 for key/payload conflict. |
| `DELETE /orders/{orderId}` | Cancels a waiting remainder. Returns 204 when cancelled, 404 when no waiting order exists. |
| `GET /order-book?limit=10` | Returns both sides in price/FIFO order; limit is per side, defaults to 50 and accepts 1–100. |
| `GET /health/live` | Application liveness. |
| `GET /health/ready` | 200 only when the engine is available; otherwise 503. |
| `GET /metrics` | Prometheus-format runtime/persistence metrics. |

Order endpoints also report engine unavailability as 503 and unexpected failures through ProblemDetails. Swagger is enabled in Development. There is currently no authentication, authorization or per-user order ownership enforcement.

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
- [SQL latency diagnostic and unresolved intermittent pause](loadtests/Reports/sql-execution-diagnostic-2026-12-10/README.md)

Benchmark cycles often include reinsertion to keep book size constant; they are not isolated single-order timings. Core nanosecond measurements exclude persistence, queueing and HTTP. API load tests run on a shared development machine and do not establish production capacity or a latency guarantee. Allocations remain; this is not a zero-allocation implementation.

## Current limits and next milestones

The journal currently replays from the beginning. Periodic durable checkpoints, retention and bounded startup time are not implemented. The API's `OrderSnapshot` is a read model, not a durable recovery checkpoint. The SQL command journal is application-level persistence, not a custom file-based WAL implementation.

Clean shutdown/restart is integration-tested. Separate-process tests also kill the engine after command append and immediately before submission-result persistence, then start a fresh process to verify repair and retry safety. These selected boundaries do not simulate power loss, a SQL Server crash, interruption during a database commit, or HTTP delivery failures. Shutdown drains accepted work without enforcing a hard cancellation deadline; a blocked SQL operation can delay it. Intermittent multi-second API delays observed in earlier load tests have not been conclusively explained or fixed.

Potential follow-up work, outside the current documented scope:

1. Extend fault coverage to uncertain commits, failure during recovery and HTTP response-loss windows.
2. A defined shutdown deadline policy and queue-saturation behavior under controlled load.
3. Durable checkpoints to reduce replay time, with measured recovery cost.
4. Instrument definitions and tick-size rules before adding multiple books, accounts or risk checks.

Those items require their own requirements and tests. Multi-instance journal ownership, replication/failover, balances, settlement, market orders and production deployment are not implemented.
