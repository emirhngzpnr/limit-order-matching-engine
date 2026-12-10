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

Next scenario: order submission/cancellation against an explicitly isolated database and engine instance.

References: [running k6 in Docker](https://grafana.com/docs/k6/latest/get-started/running-k6/), [summary options](https://grafana.com/docs/k6/latest/using-k6/k6-options/reference/).
