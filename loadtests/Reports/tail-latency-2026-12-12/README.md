# Tail latency investigation — 2026-12-12

## Problem and observed cause

Long HTTP outliers were reproduced. This change improves attribution; it does **not** claim to fix tail latency.
In the traced 20-VU run, the slow consumer spent **6,174.79 ms in `sql.find_submit`** inside a **6,190.86 ms
`queue.process`** span. Matching took **0.01 ms**. Subsequent requests spent about **6,291–6,294 ms in
`queue.wait`**, then only 2–3 ms processing. This is head-of-line blocking behind an idempotency lookup in
the existing single-consumer design, rather than slow order-book matching for these requests.

Trace `9ca8bb22b290e3386f658b9df5ad9196`, SQL lookup start `2026-12-12T13:54:12.971276Z`:

| Span | Elapsed ms |
| --- | ---: |
| HTTP POST | 6,191.27 |
| Queue wait | 0.04 |
| Queue processing | 6,190.86 |
| Idempotency lookup | 6,174.79 |
| Journal append | 4.53 |
| Matching | 0.01 |
| Result persistence | 11.46 |

See [slow consumer spans](diagnostic-attempt/slow-consumer-trace.json) and
[queued follower spans](diagnostic-attempt/trace-evidence.json). The successful EF client command log
independently recorded a **6,174 ms** key lookup at `16:54:19.1459671+03:00`.
The corresponding followers include trace `357352629875ef42ec885e5db091469c` (6,293.95 ms queue wait).
These are individual spans, not differences between unrelated percentiles.

The SQL Server-internal cause is **not proven**. After load, a diagnostic SELECT was observed waiting on
`SLEEP_BPOOL_STEAL`; a later SQL process sample reported physical-memory-low=true, with about 1.08 GiB
host memory available on a 15.82 GiB host. These observations support investigating memory/resource pressure,
but are not request-level proof of the lookup's server wait. No SQL memory configuration was changed.
The current diagnostic attempt did not reach its Query Store export, so older Query Store reports were
explicitly excluded. There is no new evidence supporting an index/cache/batching/persistence redesign.

## Implementation and alternatives

The [inventory](../../../docs/observability-inventory.md) records pre-existing signals first. Queue wait,
processing, rejection, append, lookup, result save, checkpoint save and recovery metrics were reused.
New signals are buffered depth/capacity, pending admissions, active orders/levels, pure matching time and
full checkpoint creation time. Native `System.Runtime` metrics supply GC, allocation, heap and thread-pool
signals; a second runtime instrumentation package or duplicate GC counters were unnecessary.

Book counts are maintained in O(1) alongside existing insertion/removal paths and verified by randomized
invariants. The single consumer publishes counts; scrape callbacks never enumerate/lock mutable price
levels. The weak queue registry avoids keeping abandoned engines alive. Queue gauges are process aggregates,
not coherent business snapshots. A copied ActivityContext gives each channel item its explicit HTTP parent,
independent of previous items or startup context. Persistence/matching/checkpoint spans run beneath it.
The long-lived consumer is not treated as one request trace.

Two API packages were required: OpenTelemetry ASP.NET Core instrumentation and the OTLP exporter, both
1.21.0, matching the existing SDK line. Native ASP.NET metrics/runtime meters were used without extra
packages. Manual HTTP instrumentation would duplicate framework behavior and require more maintenance.
Local Tempo 3.1.2 provides trace storage/querying through the existing Grafana deployment; metrics remain
in Prometheus. A console-only exporter would not support this correlation workflow. Tempo uses supported
monolithic local-storage configuration, not the incompatible Tempo 2.x ingester/compactor blocks.

Concrete URLs/query strings/client identity tags are removed before trace export. No order IDs, idempotency
keys, payloads or SQL statements are attached to these spans or Prometheus labels. X-Trace-Id enables client
correlation. Tracing is opt-in; diagnostic capture uses 100%, while normal configured default sampling is 10%.
See [configuration and measurement boundaries](../../../docs/tail-latency-diagnostics.md).

## Conditions

Windows host, .NET runtime 10.0.15, SDK 11.0.100 targeting net10.0, SQL Server Developer on localhost.
Prometheus 3.13.7, Grafana 13.4.0, Tempo 3.1.2 and k6 2.4.0 ran in Docker Desktop Linux containers.
SQL used local Windows authentication; no connection strings/passwords are included in these reports.
Each runner used a new guarded database and a separate API on port 5181, then removed it. The normal journal
was not used. EveryCommands=1000; normal capacity=1000, maximum pending admissions=100, admission timeout=250ms.
The overload profile retained capacity=1, pending limit=2, admission timeout=1ms.

Existing workloads were unchanged: comparison VUs 5/10/20, each 30s with 0.2s think time, then 10 partial-fill
cycles; overload 32 VUs/15s plus cleanup/backoff; snapshot 5 VUs/30s, 0.2s think time, limit=10.
A 10s scrape lead-in and 8s exporter drain were outside the k6 phases. The metrics-only control used trace
sampling=0 and no EF command logging. The diagnostic attempt used 100% traces, EF Information logging and
Query Store capture. These sequential co-located runs cannot isolate the cost of any one instrument.
The old December 10 results differ in code/configuration, including later ownership/checkpoint changes;
this is not a controlled before/after performance improvement comparison.

## Client latency and throughput

All latencies below are **milliseconds**, measured by k6. p50 is `med`. Command throughput counts POST+DELETE
attempts, including 503 in overload. Snapshot throughput counts snapshot requests. Mixed HTTP aggregate trends
include readiness/setup reads as documented in the source summaries.

| Run / operation | p50 | p95 | p99 | Max | Command or snapshot requests/s | Unexpected HTTP error rate |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Control 5 VU POST | 9.74 | 43.13 | 59.78 | 557.14 | 43.65 combined | 0% |
| Control 5 VU DELETE | 6.89 | 20.01 | 33.83 | 117.03 | same phase | 0% |
| Control 10 VU POST | 6.51 | 12.79 | 31.21 | 39.01 | 93.50 combined | 0% |
| Control 10 VU DELETE | 4.48 | 10.23 | 17.53 | 37.61 | same phase | 0% |
| Control 20 VU POST | 6.39 | 22.86 | 58.41 | **4,654.20** | 155.70 combined | 0% |
| Control 20 VU DELETE | 4.85 | 20.58 | 38.79 | **4,651.76** | same phase | 0% |
| Diagnostic 5 VU POST | 40.63 | 66.17 | 313.58 | 1,022.05 | 36.59 combined | 0% |
| Diagnostic 5 VU DELETE | 10.72 | 40.29 | 141.78 | 216.24 | same phase | 0% |
| Diagnostic 10 VU POST | 36.54 | 88.59 | 206.29 | 290.02 | 74.90 combined | 0% |
| Diagnostic 10 VU DELETE | 17.51 | 50.29 | 101.43 | 181.90 | same phase | 0% |
| Diagnostic 20 VU POST | 34.75 | 126.32 | 338.93 | **6,298.58** | 118.53 combined | 0% |
| Diagnostic 20 VU DELETE | 27.83 | 73.18 | 125.92 | 316.17 | same phase | 0% |
| Overload mixed HTTP | 5.82 | 11.15 | 26.56 | 585.25 | 317.30 command attempts | 0% unexpected |
| Snapshot GET | 1.97 | 2.59 | 3.46 | 114.26 | 24.53 snapshots | 0% |

The metrics-only 4.65s outlier demonstrates that long latency also occurs without sampled traces. It does
not establish the same internal cause, since that run intentionally has no exported trace.

Overload completed 2,348 submit/cancel cycles: 4,696 accepted commands, **436 admission-rejected attempts out
of 5,132 = 8.50% HTTP 503**. k6 deliberately treats 503 as expected here, so its zero unexpected error rate
must not be described as zero rejections. Rejection counts exactly matched engine metrics: 280 submit and
156 cancel rejections (timeout/waiter-limit). Final book and journal/result counts were verified.

## SQL latency

[EF client evidence](diagnostic-attempt/ef-command-timings.json), successful rounded command elapsed times:

| SQL client category | Count | Mean ms | Max ms |
| --- | ---: | ---: | ---: |
| Journal insert | 7,600 | 1.46 | 260 |
| Idempotency lookup | 3,805 | 2.99 | **6,174** |
| Result update | 3,805 | 2.60 | 157 |
| Checkpoint insert | 7 | 4.43 | 8 |

Client categories include network/scheduling/driver time. They are not server-only execution times. Existing
persistence histograms retain the append/find_submit/find_submit_result/save_submit_result/save_checkpoint
operation labels. Checkpoint histograms and spans cover the full operation, not just the INSERT in this table.

## Queue, GC and runtime correlation

These are **5-second sampled** values; gauge maxima are lower bounds and counter differences omit partial
scrape intervals. Allocation is process-wide, not retained bytes/order. Heap is the sum of last-GC generations.

| Phase | Queue peak / capacity | Pending peak | Thread-pool queue peak | Allocation MB/s | Heap peak MiB | GC pause delta ms | GC collections delta gen0/1/2 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Control 5 | 0 / 1000 | 0 | 0 | 2.30 | 13.27 | 16.61 | 2/0/0 |
| Control 10 | 0 / 1000 | 0 | 0 | 4.46 | 13.27 | 33.35 | 8/0/1 |
| Control 20 | 19 / 1000 | 0 | 0 | 7.89 | 13.21 | 83.37 | 75/0/0 |
| Diagnostic 5 | 4 / 1000 | 0 | 0 | 2.77 | 14.20 | 10.57 | 2/0/0 |
| Diagnostic 10 | 9 / 1000 | 0 | 0 | 5.83 | 15.16 | 28.23 | 12/1/0 |
| Diagnostic 20 | 19 / 1000 | 0 | 0 | 10.41 | 21.02 | 79.26 | 42/0/0 |
| Overload | 1 / 1 | 1 | 0 | 16.91 | 15.95 | 57.28 | 16/1/1 |
| Snapshot | 0 / 1000 | 0 | 0 | 0.26 | 6.51 | 0 | 0/0/0 |

In the diagnostic 20-VU window, the engine's total sampled GC pause increase was about 79ms over 35s;
this does not explain a single 6.17s lookup as a .NET GC pause. No sampled thread-pool backlog was observed;
short starvation between scrapes is not excluded. Normal capacity was not exhausted: 19/1000 buffered,
no sampled pending admissions. Increasing channel capacity would not make that slow head command finish
sooner. The deliberately constrained overload run did saturate and produced the expected bounded rejection.

## Validation and failed attempts

Final Release build: **0 errors, 3 existing NU1900 audit-feed connectivity warnings**. These warnings do not
establish that packages are vulnerability-free. Final Release test run: **340 passed, 0 failed, 0 skipped**,
including SQL ownership, poison command, crash/checkpoint recovery, idempotency and randomized invariants.
Seven test cases were added: three observability cases, two checkpoint success/failure cases, and two
SQL-backed HTTP/metrics cases. The existing invariant runner also validates published count consistency.
The suite used a newly migrated test database, which was removed afterward. See [validation](validation.json).

Successful end-to-end runner checks:

| Profile | Submit rows | Cancel rows | Durable results | Empty book | Database removed |
| --- | ---: | ---: | ---: | --- | --- |
| Control comparison + matching | 4,445 | 4,435 | 4,445 | yes | yes |
| Overload | 2,348 | 2,348 | 2,348 | yes | yes |
| Snapshot | 0 | 0 | 0 | yes | yes |

Failures were retained and were **not counted as passes**:

- [Initial traced comparison](failed-attempt/outcome.json): 20-VU HTTP timeouts near 10s, 21 failed checks,
  and failed final snapshot; no following matching phase was run. Some unfinished spans were unavailable.
- [SQL diagnostic attempt](diagnostic-attempt/outcome.json): k6 workflows passed and HTTP book was empty,
  but post-load SQL count verification timed out. Database cleanup succeeded. It is useful latency evidence,
  not a completely verified successful runner. Query Store results from an older run were not substituted.
- An early control capture failed due to UTC DateTime parsing; the collector was fixed and the control was
  rerun successfully. An early snapshot runner expected the wrong summary filename; it was corrected and
  rerun successfully. Workload thresholds were not weakened.
- The first full test invocation used a non-existent placeholder base database and had 337 passes/3 failures.
  A separate migrated suite database fixed the environment; all 340 then passed without changing expectations.

Collector/Compose syntax checks passed. Grafana served **23 panels** and its Tempo data source health was OK.
No benchmark or load generator was run concurrently with the final test suite. Builds/scrape drain periods
were outside measured k6 intervals. Raw logs, raw series, credentials and connection strings remain outside Git.

## Changed files and behavioral difference

See the [complete source/configuration file manifest](changed-files.json).

Production: `OrderBook.cs`, new `OrderBookCounts.cs`; processor, SQL store, recovery and diagnostics in
Persistence; queue request/context, queue consumer, EngineMetrics and new EngineGaugeState in Runtime;
API Program, package references and SafeTraceProcessor. No matching policy, SQL schema, journal retention,
ownership or persistence ordering was changed.

Before: existing aggregate metrics could not distinguish matching from SQL or connect a waiting request to
its processing trace; live queue/book gauges and native runtime metrics were not exported. After: these
boundaries and counts can be correlated while preserving single-consumer operation. Direct domain benchmark
calls still do not include the processor's matching histogram, by design.

Tests: ObservabilityTests, OrdersApiTests, CheckpointRecoveryMetricsTests and OrderBookInvariantRunner.
Operations: Compose/Tempo, Grafana data sources/dashboard, load runner, TelemetryDiagnostics, SQL diagnostic
classification and opt-in k6 trace correlation. Documentation: repository/testing/monitoring/load-test READMEs,
inventory, workflow and this report. No test was deleted or weakened.

## Cost, limits and remaining risk

Counts are O(1); consumer publication uses four integer writes, not a full snapshot/allocation per request.
Activities, histogram recording and trace export have overhead; native runtime collection and scrapes add
work. The diagnostic allocation rates include EF logging, trace recording and all API activity. The sequential
runs do not isolate instrumentation-only CPU/allocation cost, so no overhead percentage or performance
improvement is claimed. Weak registry cleanup prevents dead engine registrations accumulating indefinitely.

Full tracing, Docker, SQL and the development IDE share one host. Sampled metrics cannot prove absence of
short spikes, and trace selection/export can omit the stalled command until its span completes. A bounded
stage search was added to capture the slow consumer itself, rather than only the longest queued followers.
Checkpoints and recovery are observable but this task did not benchmark incremental recovery speed again.
The 10-cycle matching probe is a functional check, not a sustained matching capacity benchmark.

The remaining material issue is SQL lookup tail latency and the unproven server-internal cause. Resource
pressure is worth reproducing in an isolated environment with server wait evidence aligned to the lookup.
No index, cache, batching, retry, queue-capacity or persistence architecture changes were made.

Suggested commit: `Add correlated engine telemetry and tail-latency diagnostics`.
