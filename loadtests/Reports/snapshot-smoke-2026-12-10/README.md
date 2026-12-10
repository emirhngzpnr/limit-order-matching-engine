# Snapshot API smoke run: 2026-12-10

Repository revision: `0740f0f`. No application code changed for this test. API: Release, net10.0, running on Windows. Generator: `grafana/k6:2.4.0` in Docker Desktop, alongside Prometheus and Grafana on the same development machine. This was a single short run, without a dedicated warm-up or CPU/temperature/background-load capture.

The initial and final book snapshots both returned 2 buy orders and 0 sell orders with a per-side limit of 100. The script only reads readiness and snapshots; it does not seed or modify the book. This small existing book is not representative of a large populated book.

## Workload and outcome

5 constant virtual users, 30 seconds, a 0.2-second pause per iteration, snapshot limit 10. This closed workload produces a response-dependent arrival rate, not a fixed target rate. One setup readiness request is excluded from the custom snapshot metrics below.

| Metric | Result |
| --- | ---: |
| Snapshot requests | 740 |
| Snapshot requests/second | 24.63 |
| Failed snapshot HTTP requests | 0 |
| Response checks passed | 1,480 / 1,480 |
| Snapshot HTTP mean | 1.943 ms |
| Snapshot HTTP median | 1.852 ms |
| Snapshot HTTP p95 | 2.590 ms |
| Snapshot HTTP p99 | 4.667 ms |
| Snapshot HTTP maximum | 6.932 ms |

k6 exited with code 0; all configured thresholds passed. No latency threshold was imposed. HTTP duration covers sending, waiting and receiving; it is not the isolated matching algorithm time. The main setup does not exercise command persistence, idempotency or SQL writes.

## Prometheus observation

The queries in `prometheus-observation.json` were evaluated at Unix second 1796898275, near the summary timestamp, using a trailing 60-second window:

| Metric | Observation |
| --- | ---: |
| Snapshot waiting p95 | about 0.0967 ms |
| Snapshot processing p95 | about 0.0374 ms |
| Completed snapshot rate | about 11.75/s |

The 60-second server window includes idle time and may include snapshot requests outside the 30-second k6 run; its rate is not expected to equal k6's full-run rate. Histogram quantiles are bucket estimates. These server percentiles must not be subtracted from client percentiles to infer network or serialization time. This observation is not an exact per-request trace.

## Files and interpretation

- `summary.json`: original generated k6 summary and scenario configuration, reviewed before preservation. No response bodies or credentials are exported.
- `prometheus-observation.json`: query expressions, evaluation time and results.

The raw k6 failure Rate uses generic Boolean sample fields: `passes` counts true (failed-request) samples and `fails` counts false samples. Here the failure rate is 0, with 0 true samples and 740 false samples; `fails: 740` inside that Rate does not mean 740 HTTP failures. The console overview explicitly names failed-request count to avoid ambiguity.

This run validates the load-test plumbing and light concurrent reads. It does not establish maximum API throughput, sustained production p99, queue saturation behavior, SQL-write capacity or a latency guarantee.
