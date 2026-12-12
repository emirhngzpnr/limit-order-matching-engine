# Tail latency diagnostics

## Boundaries and inventory

See [the inventory](observability-inventory.md) for reused signals. Existing histogram names and labels remain compatible.
`matchengine.request.wait.duration` is request creation to consumer start, including admission wait.
`matchengine.request.processing.duration` includes validation, SQL, matching, result save and any due checkpoint.
`matchengine.matching.duration` isolates `OrderBook.Submit`; it is not HTTP latency or total command time.
`matchengine.checkpoint.duration` includes export plus the existing `save_checkpoint` persistence operation
(serialization, boundary checks and SQL save). Nested durations overlap: do not sum them.
SQL operation histograms measure client elapsed time, not SQL Server execution alone.

Queue depth is the buffered channel count; it excludes the active consumer and pending admissions.
Pending admissions counts callers waiting to enter the channel. Capacity is exported for interpreting depth.
Active orders and price levels are published at completed consumer boundaries (including recovered state).
The scrape thread never reads mutable book collections. Gauges aggregate live queues in this process and
are removed on consumer termination; they are not a transactionally coherent book snapshot.
GC/heap/allocation/thread-pool signals use the native .NET 10 `System.Runtime` meter.
Allocation rate is the derivative of total allocated bytes; heap gauges describe the last collection.

## Traces

The optional API exporter uses OTLP/HTTP protobuf. Start `docker compose up -d` for Prometheus, Grafana and
Tempo, then set these variables **in the terminal that starts the API**:

```powershell
$env:Tracing__OtlpEndpoint = 'http://localhost:4318/v1/traces'
$env:Tracing__SamplingRatio = '0.1'
dotnet run -c Release --project MatchEngine.Api --launch-profile http
```

Without an endpoint, no root traces are sampled/exported. The configured endpoint is a trusted destination;
never place credentials in the URI. SQL connection information remains in the existing local environment.
No SQL text, payload, OrderId or IdempotencyKey is attached by these sources. Concrete request URLs, query
strings, client address and user agent tags are removed before export. Route templates remain available.
HTTP responses expose `X-Trace-Id` for correlation; it is never a Prometheus label.

The request object copies `ActivityContext` before channel admission. The long-lived consumer does not
inherit an HTTP/startup activity: it creates `queue.wait` and `queue.process` spans with each item's explicit
parent. Matching and persistence spans are children of `queue.process`, even after asynchronous awaits.
Queue waiting starts at request creation; rejected requests never produce a processing span. Admission
rejection counters and the HTTP span cover that path. Recovery is a separate startup trace.
Grafana's provisioned Tempo data source and dashboard link open trace exploration.
Local Tempo is an unauthenticated development service bound to host loopback; it is not a production trace
storage/security configuration. Its named volume is persistent; `compose down` does not delete it.

## Repeatable experiments

The existing workload VUs, durations, think time, thresholds and overload queue settings are unchanged.
The runner always creates and removes a new guarded `MatchEngine_Load_<GUID>` database, uses only port 5181,
and refuses to attach to a pre-existing API. It does not stop the normal API or modify its journal.

```powershell
# Use the existing local MATCHENGINE_SQL_CONNECTION; never paste its value into a report.
./loadtests/Run-IsolatedWriteTest.ps1 -Profile Compare -CaptureTelemetry -TraceSamplingRatio 0
./loadtests/Run-IsolatedWriteTest.ps1 -Profile Compare -CaptureTelemetry -SqlDiagnostics
./loadtests/Run-IsolatedWriteTest.ps1 -Profile Overload -CaptureTelemetry
./loadtests/Run-IsolatedWriteTest.ps1 -Profile Snapshot -CaptureTelemetry
```

Capture mode defaults to **100% tracing for diagnosis**, not a production recommendation. It adds a
10-second scrape lead-in and 8-second export drain outside measured k6 phases. Logging/Query Store in
`-SqlDiagnostics`, tracing, metrics scraping and co-located containers all affect results. The control uses
zero trace sampling, with the same metrics and workload. Record the difference without attributing it
solely to tracing: these are sequential local runs, not randomized controlled trials.

Ignored output includes `tail-telemetry.json` (phase ranges, 5-second metrics, selected bounded traces),
`final-metrics.prom`, k6 summaries and existing SQL diagnostics. k6 logs only trace IDs, elapsed time,
operation, status and UTC time for responses >=100ms when capture is enabled. Collector calls have timeouts.
Unavailable traces are explicitly marked (sampling/drop/incomplete spans can cause missing evidence).
Post-failure capture is best effort and never converts a failed workload into success. Verify run IDs
before copying summaries: a failed phase may leave an older successful phase-specific file behind.

Use k6 `med`, `p(95)`, `p(99)` and `max` for client latency; count/rate for throughput. The overload profile
intentionally accepts 503 in `http_req_failed`; report admission rejections separately as a fraction of
command attempts. Prometheus histogram percentiles are estimates. Five-second gauge maxima are lower
bounds on peaks; a zero sampled thread-pool queue does not rule out brief starvation. Counter differences
across sampled endpoints omit partial scrape intervals. Never subtract p99 values to infer stage time.

Correlate a particular trace's queue/persistence/matching spans with the same UTC interval's runtime
metrics. Query Store aggregates plans, waits and compile time; it cannot prove which individual request
was delayed. A long client SQL span can include scheduling, serialization, network and SQL execution.
Do not change indexes, caching, batching or persistence architecture without evidence that distinguishes
them. Closed-loop k6 workloads with think time do not establish maximum sustainable throughput or SLOs.

Measured results: [2026-12-12 investigation](../loadtests/Reports/tail-latency-2026-12-12/README.md).
