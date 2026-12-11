# Controlled admission-overload observation

Base revision: `77a1962`, with the runtime counter, dashboard and Overload profile introduced in this change. Command: `pwsh -File loadtests/Run-IsolatedWriteTest.ps1 -Profile Overload`.

The Release/net10.0 API ran on its own port 5181 with a fresh SQL Server journal. k6 ran locally in Docker: 32 constant VUs for 15 seconds, with a 30-second grace period. Actual k6 execution finished in about 16.2 seconds with zero interrupted iterations. API build/setup/verification/cleanup time is additional.

Only the child API used **capacity 1, two admission waiters and a 1 ms admission budget**. These intentionally reduced limits exercise overload; normal defaults remain 1,000 / 100 / 250 ms. The generator, SQL Server and monitoring share a development machine. This is not a default-capacity benchmark or a latency SLO result.

## HTTP and persistence accounting

| Observation | Count |
| --- | ---: |
| Accepted POSTs | 2,139 |
| Admission-rejected POSTs | 307 |
| Accepted DELETEs | 2,139 |
| Admission-rejected DELETEs | 134 |
| Total command HTTP attempts | 4,719 |
| Completed buy/cancel workflows | 2,139 |
| Unexpected outcomes | 0 |
| Failed checks | 0 of 7,306 |

All buys were one unit at 100, so no cross-user matching occurred. Each accepted buy was cancelled by its owner. On 503, callers waited one second plus up to 100 ms jitter; cancellation retries used a bounded cleanup budget. POST rejections were new-demand attempts, not retries of an earlier submission. Input validation, retry and matching correctness have separate automated tests.

503 was explicitly classified as an expected k6 status. Therefore `http_req_failed=0` means no unexpected status/transport failures; it does **not** mean zero rejected requests. There were 441 measured 503 responses, each checked for `Retry-After: 1` and traced ProblemDetails. No latency acceptance threshold was applied.

Independent SQL checks found exactly **2,139 submit commands, 2,139 cancel commands and 2,139 saved keyed submit results**. Rejected attempts added no journal rows. The final book was empty and the generated database was removed. The runner refuses to use an existing API on 5181 and does not use the normal API's journal.

## Exact admission-counter comparison

The runner read cumulative `/metrics` counters from the still-running isolated API after the workload, before stopping it:

| Request type | Reason | Count |
| --- | --- | ---: |
| submit | waiter_limit | 64 |
| submit | timeout | 243 |
| cancel | waiter_limit | 4 |
| cancel | timeout | 130 |

The submit total is 307 and the cancel total is 134, matching k6's rejected responses exactly. All 441 rejections were accounted for. The counter has bounded request-type/reason labels; it does not contain order IDs or idempotency keys. Rejections do not contribute to the processed-request counter or processing error ratio.

The admission-rate query also succeeded in Prometheus with four series for the recorded test interval, and the provisioned Grafana dashboard exposed panel 11 with the expected query. This was verified through their APIs, not a visual screenshot review. The Prometheus rate values are extrapolated over a one-minute window and are not exact workload totals; short duration and initial scrape timing affect them. Use the raw end-of-run counter export for the exact comparison.

Local history link (requires this machine's monitoring volumes): [recorded Grafana time range](http://localhost:3000/d/matchengine-overview?var-job=matchengine-write-loadtest&from=1796980985820&to=1796981013983).

## Interpretation

Both rejection paths were observed while accepted workflows completed and the book returned to empty. This supports the accounting and cleanup behavior for this short closed workload. It does not establish maximum fixed-rate throughput, fairness, optimal limits, a process-memory bound or resolution of the earlier intermittent multi-second pause. Backoff changes offered load, and rejected requests make aggregate HTTP latency unsuitable as a measure of accepted-order execution time.

Reviewed summary files contain configuration, counts and metric aggregates. Raw API/migration logs and credentials remain outside Git. The runner cleaned its process/database and removed the temporary Prometheus target; monitoring services remain available for inspecting retained history.

## Functional validation caveat

The first full-suite run completed with 168 passing tests and one failure: the buy/waiter-limit API case timed out on its final SQL `CountAsync` verification (30-second command timeout). The targeted metric/API tests and isolated overload run had passed. The query delay's cause was not established, and no SQL timeout was increased. API metric tests were subsequently moved to the existing non-parallel metrics collection to isolate their process-global counter assertions, which were strengthened to require exactly one exported rejection with the expected labels. This test isolation is not evidence that the SQL delay was fixed; the earlier intermittent-latency limitation remains open.

The final Release build passed and the full suite then passed all **169 tests** against a newly migrated, isolated LocalDB instance; that database and instance were cleaned up. Sanitized TRX totals are in `functional-validation.json`. Existing NU1900 vulnerability-feed connectivity warnings remain and were not suppressed.

The ordinary `Smoke` profile was also rerun to exercise the pre-existing runner branch: 685 buy/cancel cycles and 10 partial-matching workflows passed with zero HTTP/check failures. SQL verification found 705 submits, 695 cancellations and 705 saved keyed results; the final book was empty and its generated database was removed. Counts are preserved in `smoke-regression-verification.json`. This is a functional regression check, not a new performance baseline. Both load-test database absences were independently verified after cleanup, and port 5181 was released.
