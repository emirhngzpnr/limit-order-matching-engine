# API load tests

## Snapshot smoke test

Start the Release API on port 5171 with its SQL environment variable set. Monitoring is optional for running k6, but start it to observe queue metrics. This test runs locally in Docker, not Grafana Cloud; it receives no Grafana password or SQL connection string.

From the repository root:

```powershell
docker compose -f loadtests/compose.yaml config --quiet
docker compose -f loadtests/compose.yaml run --rm k6
```

Open the [engine dashboard](http://localhost:3000/d/matchengine-overview) during the test. Select the last 5 or 15 minutes and allow for the 5-second scrape interval and 1-minute rate windows. The load generator is a separate Compose project; starting monitoring alone does not start a load test.

### Workload and checks

- 5 constant virtual users for 30 seconds, with a 0.2-second pause after each response. This is a closed workload, not a fixed requests-per-second target. As response time increases, generated request rate decreases.
- One readiness request in setup, followed only by GET `/order-book?limit=10`. No orders or cancellations are submitted; response bodies are not exported.
- Every snapshot must return 200 and JSON with buy/sell arrays of at most 10 entries each. HTTP failures and failed checks cause a nonzero k6 exit code. At least one snapshot must execute.
- No invented latency SLO is enforced. Record p50/p95/p99 first, then choose justified goals.
- `snapshot_http_duration` covers k6 HTTP sending/waiting/receiving time. Connection setup is measured separately by k6; this metric is not core matching time. The general HTTP metrics also include the setup readiness request, while the custom snapshot metrics exclude it.

### Results and limits

The summary is written to `loadtests/results/snapshot-summary.json` (Git-ignored and overwritten on the next run). Preserve only reviewed reports under `Reports/`. The result includes metric summaries and configuration, not SQL credentials, authorization headers or order bodies.

The API, load generator and monitoring share one development machine. CPU scheduling, Docker networking, background work and the current book state influence the result. A short five-user smoke test does not establish maximum capacity, queue saturation, production p99 or SQL-write performance. Snapshot queries do not append SQL commands, so the SQL panel may remain empty.

The initial book is not seeded or reset by this script. Record book size and test environment with any report; comparisons with a different book state are not equivalent. The test has no dedicated warm-up phase. Keep core BenchmarkDotNet results separate from API load-test results.

## Isolated write scenarios (Windows / PowerShell 7)

Keep the normal API on 5171. In a PowerShell 7 terminal with `MATCHENGINE_SQL_CONNECTION` configured, run:

```powershell
pwsh -File loadtests/Run-IsolatedWriteTest.ps1
```

For one bounded concurrency comparison (5, then 10, then 20 users, 30 seconds each):

```powershell
pwsh -File loadtests/Run-IsolatedWriteTest.ps1 -Profile Compare
```

The default `Smoke` profile remains 5 users followed by the single-user matching probe. `Compare` runs the same submit/cancel workflow at each user count, then the matching probe. It preserves each phase as `orders-concurrent-vus5-summary.json`, `orders-concurrent-vus10-summary.json`, and `orders-concurrent-vus20-summary.json`; phase boundaries are recorded in `write-verification.json`.

The comparison uses sequential phases in one fresh database and process: each phase begins/ends with an empty book, but later phases have a larger journal and a warmer process. It is not a randomized or warm-up-controlled experiment. Offered load remains closed-loop with a 0.2-second pause, so this does not determine maximum fixed-rate capacity. Even 20 callers do not fill a 1,000-entry queue; saturation/backpressure is a separate behavior to validate.

Prerequisites: Docker Desktop, restored .NET projects, the `dotnet-ef` tool, and permission to create/drop databases on the configured SQL instance. Run `docker compose up -d` first if monitoring was not started after updating its configuration.

The runner builds the Release API into a separate ignored output directory (avoiding DLL locks from the normal running API), replaces only the database name in the connection string with a generated `MatchEngine_Load_<GUID>` name, applies migrations, and starts its own API child process on 5181. It refuses to run if that port is already occupied. The normal API process and journal are not used. k6 receives only the dedicated URL and a non-secret run identifier; it receives no SQL credentials or Grafana password.

Two scenarios run sequentially:

1. `orders-concurrent`: 5 VUs for 30 seconds. Each submits a buy and cancels its own order. All commands are buys, preventing cross-user matching in the shared book. This exercises concurrent HTTP callers, the serial queue, idempotency lookup/result persistence, command append and cancellation.
2. `orders-matching`: 1 VU, 10 iterations. Each submits a sell for 5, a buy for 2, verifies the trade IDs/price/quantity and remaining 3, then cancels the remainder. This is a small matching correctness/latency probe, not a concurrent matching capacity test. Merely assigning different prices to VUs would not isolate them from crossing each other's orders.

Every POST uses a new idempotency key. Retry and conflict workloads are separate future scenarios. Both scripts require an empty book before and after the scenario. HTTP/check failures fail the run. No arbitrary latency SLO is asserted.

Afterward, the runner verifies that SQL submit/cancel counts equal completed workflows, every submit has a saved result and idempotency key, and the book is empty. It stops only its own API child, removes only the generated database (with an exact-name guard), restores the caller's environment variable, and unregisters the temporary Prometheus target. It force-stops the child after requests finish; this does not validate graceful shutdown or crash recovery.

In Grafana select **API instance = matchengine-write-loadtest**. Prometheus discovers the temporary target through the ignored file under `monitoring/prometheus/test-targets/`. Once cleanup removes the target, scrape status becomes unavailable; choose the test time range to view its stored history. Job labels keep normal and test API series separate.

Reports are written to `loadtests/results/orders-concurrent-summary.json`, `orders-matching-summary.json` and `write-verification.json`. Build/migration/API/cleanup logs also stay in this ignored directory: they can contain machine/server details and must be reviewed before sharing. No connection string or database credentials are written into the public configuration or reviewed result reports. If setup fails, inspect the ignored logs; do not paste them publicly without reviewing them.

This is a controlled development-machine smoke run, not a fixed-rate capacity test. The generator, SQL Server, two APIs and monitoring can contend for host resources. Each invocation starts a fresh database; initial/cold behavior and lack of a dedicated warm-up affect the measurements.

References: [running k6 in Docker](https://grafana.com/docs/k6/latest/get-started/running-k6/), [summary options](https://grafana.com/docs/k6/latest/using-k6/k6-options/reference/).

## Controlled overload profile

```powershell
pwsh -File loadtests/Run-IsolatedWriteTest.ps1 -Profile Overload
```

This separate profile runs `orders-overload.js` with 32 constant VUs for 15 seconds and up to 30 seconds to finish in-flight workflows. It uses a fresh journal and its own API on 5181. Only this child gets deliberately small queue settings: capacity 1, maximum 2 admission waiters, admission budget 1 ms. Normal API settings remain 1,000 / 100 / 250 ms. It does not run the ordinary matching scenario and is not a measurement of production capacity.

Each workflow submits a new buy of one unit at 100. Accepted buys are cancelled by their owner. A 503 must carry `Retry-After: 1` and traced ProblemDetails; the caller waits one second plus 0–100 ms jitter. Admission-rejected cancellations are retried for up to 20 seconds so accepted orders can be cleaned up. Rejected POSTs are new-demand attempts, not retry/idempotency traffic. Transport errors, unexpected statuses, incomplete cancellation or a nonempty final book fail the run. The grace period allows cancellation retries to finish; accepted-workflow counts and SQL state must still match before a run is declared successful.

503 is explicitly an expected k6 response status in this profile, so `http_req_failed=0` means no *unexpected* HTTP/transport failures, not zero 503s. Separate counters report accepted and rejected POST/DELETE attempts, and the checks validate every overload response. At least one completed workflow and one rejected POST are required; otherwise the profile fails instead of claiming to have tested overload. There is no latency SLO threshold.

After k6 completes, the runner checks SQL submits/cancellations/results against accepted responses, then reads the dedicated API's cumulative `/metrics` admission counters and checks submit/cancel rejection totals against k6's 503 totals exactly. It exports only bounded request-type/reason/count rows in `overload-admission-metrics.json`. It records the reduced queue settings in `write-verification.json`; command rows from rejected attempts must not appear in the journal. Cleanup remains the same guarded child/database cleanup used by the other profiles.

The Grafana admission panel uses scraped rates, not these exact end-of-run counts. Scrape intervals, extrapolation, missing initial samples and short duration affect rate/increase queries. Select `matchengine-write-loadtest` and the recorded test time range. A stopped test API will no longer be a live target. Unit tests deterministically exercise both rejection reasons; a load run need not reproduce a particular reason split.

This is a closed workload with backoff on a shared development machine. It validates rejection accounting and workflow cleanup under intentionally reduced limits. It does not tune the defaults, prove fairness between endpoints, determine fixed-rate maximum throughput or establish an end-to-end latency guarantee. See the [recorded overload probe](Reports/admission-overload-2026-12-11/README.md).

Reference: [k6 expected-status classification](https://grafana.com/docs/k6/latest/javascript-api/k6-http/set-response-callback/).

## Optional SQL latency diagnostic

To distinguish EF command elapsed time from SQL Server execution/compile/wait observations:

```powershell
pwsh -File loadtests/Run-IsolatedWriteTest.ps1 -Profile Compare -SqlDiagnostics
```

This mode enables Query Store runtime and wait capture only on the generated test database, before starting the isolated API. It requires SQL Server 2017 or newer and permission to change that database's Query Store settings/read its diagnostic views. It was exercised on SQL Server 2022 Developer. The normal API/database configuration is unchanged. A database-name guard rejects diagnostics against other database names.

EF command logging is enabled only in the child process. Sensitive-data logging is not enabled. Raw JSON console logs stay under ignored `results/`; do not publish them. `ef-command-timings.json` contains operation names and rounded client elapsed times; `sql-diagnostics.json` contains aggregate Query Store durations, compilation counts, waits and operator/index names. SQL text, plan XML, parameter values, connection strings and physical file paths are excluded from these exports. Default-trace file-growth observations are optional and marked unavailable when they cannot be read.

Query Store is an aggregate diagnostic source, not an exact command journal. Counts can lag the completed requests; validate persistence using `write-verification.json`. Compile counts are query-level values repeated across that query's plan rows and must not be summed across plans. EF elapsed time includes server/network/client scheduling effects; SQL runtime and compilation are separate observations. These measurements cannot be subtracted to identify a precise per-request network or GC delay.

Query capture and command logging add overhead and change the experiment. Keep diagnostic results separate from ordinary performance baselines. A run without a long pause does not resolve an intermittent latency issue. Do not change indexes, statistics settings or timeouts solely because a previous run was slow.

References: [Query Store data collection](https://learn.microsoft.com/en-us/sql/relational-databases/performance/how-query-store-collects-data?view=sql-server-ver16), [Query Store monitoring](https://learn.microsoft.com/en-us/sql/relational-databases/performance/monitoring-performance-by-using-the-query-store?view=sql-server-ver16), [EF Core logging](https://learn.microsoft.com/en-us/ef/core/logging-events-diagnostics/simple-logging).

## Tail latency and tracing

See [the observability inventory](../docs/observability-inventory.md) and
[diagnostic workflow](../docs/tail-latency-diagnostics.md). `-CaptureTelemetry` adds optional phase-correlated
Prometheus/Tempo evidence without changing the existing workload settings. `-TraceSamplingRatio 0` is the
metrics-only control. `-Profile Snapshot` repeats the existing read workload against the isolated database.
