# Bounded 5/10/20-user write comparison

Base repository revision: `9693a7b`. Production application code is unchanged. The runner's `Compare` profile executes the same buy/cancel workload at 5, then 10, then 20 VUs for 30 seconds each, followed by a single-user, 10-cycle matching probe. Each cycle has a 0.2-second pause. All phases share one freshly created SQL database and Release/net10.0 API process on 5181; the book is empty at phase boundaries, but the process warms and the journal grows. Order and environmental effects are not controlled by this sequential experiment.

## Attempts and verification

- `attempt-1/`: all k6 checks passed, but the wrapper's OrderedDictionary/property-filter aggregation returned an empty total before SQL verification. The wrapper failed and cleaned up. The original reports are retained, including the 4.409-second POST outlier in the 10-user phase. This is not a fully verified run.
- `verified-run/`: the aggregation was corrected to use PSCustomObject phase records. All k6 phases, journal/result checks and cleanup then passed. This is the verified result below. No API performance fix was applied between attempts.

## Verified client results

| VUs | Completed cycles | Command requests | POST mean | POST p95 | POST p99 | POST maximum | DELETE p95 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 5 | 582 | 1,164 | 52.058 ms | 21.227 ms | 342.024 ms | 4,722.780 ms | 12.757 ms |
| 10 | 1,402 | 2,804 | 8.264 ms | 14.281 ms | 34.538 ms | 209.821 ms | 12.099 ms |
| 20 | 2,299 | 4,598 | 52.132 ms | 26.976 ms | 64.192 ms | 4,940.387 ms | 23.427 ms |

Consult the preserved JSON for full statistics; values here are rounded. HTTP failure rate was 0 and all response checks passed in every phase. No latency SLO was configured, so a passing k6 exit code does not mean latency is acceptable.

The additional matching probe completed 10 cycles (30 commands) with no failed checks. SQL verification confirmed 4,303 submit rows, 4,293 cancellation rows, and 4,303 saved keyed submit results. The final book was empty and the generated database was removed. Raw verification is in `verified-run/write-verification.json`.

## Outstanding latency issue

Several-second POST latencies recurred; they are not hidden by the p95 values or treated as fixed by a successful rerun. The first attempt's coarse server observation found one submit processing measurement above one second and nine submit waiting measurements above one second, while the command-append histogram had no measurement above one second at that observation. See `attempt-1/tail-observation.json` for expressions and scope. Prometheus stores the one-second bucket label as `1.0` in this setup.

This narrows the observation but does not identify a cause. The existing persistence metric covers only command append. Idempotency lookups and saving the result are currently inside total processing but not separately instrumented; SQL waits, GC, scheduling and host effects have not been traced. The next bounded investigation is to instrument those persistence operations, then collect targeted evidence if necessary. Do not change matching data structures based on this report alone.

Follow-up: the [idempotency timing diagnostic](../idempotency-diagnostic-2026-12-10/README.md) adds those scopes and records a reproduced pause in the result-save scope. The earlier raw reports remain unchanged.

## Limits

These are closed-loop workloads: a slow response reduces offered rate. The API, SQL Server, load generator and monitoring share a development machine. There is no dedicated warm-up, randomized phase order, CPU/GC capture or large seeded book. Twenty sequential callers do not saturate a 1,000-entry channel. This comparison does not establish maximum fixed-rate capacity, queue-overflow behavior or production p99.

`verified-run/prometheus-observation.json` uses trailing 20-second server windows near each phase end. Those bucket-based estimates cover different windows than the full 30-second client summaries; do not subtract their percentiles to infer component time.
