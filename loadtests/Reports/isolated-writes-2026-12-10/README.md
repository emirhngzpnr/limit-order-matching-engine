# Isolated write scenarios: 2026-12-10

Base repository revision: `c8fc9af`. The scripts and monitoring selector are introduced with this report; production application code is unchanged. The API was built in Release/net10.0 into a separate output directory, ran on Windows at port 5181 with environment `LoadTesting`, and used a newly generated SQL Server database. The normal API remained on 5171. k6 image: `grafana/k6:2.4.0`.

The load generator, SQL Server, APIs, Prometheus and Grafana shared one development machine. API logging was reduced to Warning. There was no dedicated warm-up or capture of CPU temperature/background work. These short scenarios are functional smoke measurements, not saturation or production-capacity results.

## Concurrent submit/cancel

5 VUs for 30 seconds, 0.2-second pause per cycle. Each cycle submits a buy for 5 at 100, then cancels that same order. Using only buys prevents users from matching each other's orders in the shared book.

| Metric | Result |
| --- | ---: |
| Completed cycles | 694 |
| Command HTTP requests | 1,388 |
| HTTP failure rate | 0 |
| Checks | 2,783 passed, 0 failed |
| POST mean | 10.185 ms |
| POST median | 7.079 ms |
| POST p95 | 14.380 ms |
| POST p99 | 29.271 ms |
| POST maximum | 340.614 ms |
| DELETE mean | 5.551 ms |
| DELETE p95 | 10.873 ms |
| DELETE p99 | 19.649 ms |
| DELETE maximum | 25.920 ms |

The maximum POST observation is retained rather than hidden behind percentiles. No tracing was collected to attribute that outlier. The closed workload reduces arrival rate when responses slow down; it does not establish a fixed-rate capacity.

## Partial matching and remainder cancellation

One VU ran 10 fixed iterations after the concurrent scenario had finished with an empty book. Each iteration submitted a sell for 5, bought 2, checked the exact trade IDs/price/quantity and remaining sell quantity 3, then cancelled the remainder.

- 10 completed workflows and 30 command HTTP requests.
- 117 checks passed; HTTP failure rate 0.
- POST mean 4.366 ms, p95 7.378 ms; DELETE mean 2.256 ms, p95 2.910 ms.
- This is a small sequential correctness/latency probe, not concurrent matching throughput. Different prices alone would not isolate VUs from crossing each other's orders.

## Database and lifecycle verification

`write-verification.json` records the actual checks:

- Submit journal rows: 714, matching 694 + 2 * 10.
- Cancel journal rows: 704, matching 694 + 10.
- All 714 submits had idempotency keys and saved results.
- Final isolated book: empty.
- The runner stopped its own API child and successfully removed its generated database. It does not test graceful shutdown or recovery.

The normal API was checked afterward: readiness 200, with the same observed 2 buys and 0 sells. Its connection string/database were not supplied to k6. Logs with potential machine/server details remain Git-ignored; reviewed summaries contain no credentials or response bodies.

## Prometheus observation

At Unix second 1796899033, a trailing 60-second window covered the concurrent phase, the matching probe and idle/setup time. Job: `matchengine-write-loadtest`.

| Metric | Approximate p95 |
| --- | ---: |
| SQL command append | 4.231 ms |
| Submit processing | 4.876 ms |
| Cancel processing | 4.105 ms |
| Submit waiting | 9.666 ms |
| Cancel waiting | 9.549 ms |

These are bucket-based server estimates for a different aggregation window than the client summaries. Do not subtract percentiles or attribute the difference to one component. SQL append measures only the command SaveChangesAsync call; it excludes idempotency queries and saved-result updates.

## Preserved files

- `orders-concurrent-summary.json`: original concurrent k6 summary.
- `orders-matching-summary.json`: original sequential matching summary.
- `write-verification.json`: journal counts, final state and cleanup status.
- `prometheus-observation.json`: expressions, evaluation timestamp and results.

Next measurements should vary offered load deliberately, separate warm-up from measurement, and include larger books before making capacity claims. Retries/conflicts, overload, shutdown and recovery remain distinct scenarios.
