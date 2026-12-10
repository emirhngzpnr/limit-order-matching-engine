# SQL execution diagnostic

Base revision: `a06b2dd`, with the opt-in PowerShell diagnostic changes in this commit. SQL Server 2022 Developer, Release/net10.0 API, fresh isolated database, local Docker k6 and monitoring. Command: `pwsh -File loadtests/Run-IsolatedWriteTest.ps1 -Profile Compare -SqlDiagnostics`.

This run did **not reproduce** the previous multi-second pause. It is not a performance fix. Query Store capture and EF command logging add diagnostic overhead; the phases share a process and growing journal, have no dedicated warm-up, and run a closed workload on one development machine.

| VUs | POST p95 | POST p99 | POST max | DELETE max |
| ---: | ---: | ---: | ---: | ---: |
| 5 | 17.264 ms | 30.896 ms | 354.515 ms | 33.063 ms |
| 10 | 30.825 ms | 47.396 ms | 68.932 ms | 60.840 ms |
| 20 | 15.995 ms | 38.695 ms | 68.114 ms | 64.296 ms |

## Completed work

- 5/10/20-user phases completed 692 / 1,377 / 2,803 buy/cancel cycles; the matching probe completed 10 workflows. All HTTP/check thresholds passed, with no latency acceptance threshold configured.
- The journal contained exactly 4,892 submissions and 4,882 cancellations. All 4,892 submit results were persisted, the book was empty, and the generated database was removed.
- EF successful command observations: 9,774 inserts (maximum 10 ms), 4,892 key lookups (maximum 17 ms), and 4,892 result updates (maximum 54 ms). No observed successful command exceeded one second. Durations are rounded client elapsed time, not isolated server execution.
- Query Store captured result-update execution maxima of 0.535 and 2.755 ms across two plans. Query-level compile count was 64, mean compilation 10.844 ms, last compilation 52.090 ms. These compilation fields repeat across plan rows; they are not per-plan counts. They do not establish why the earlier pause occurred.
- The earlier update plan used a clustered-index scan; the later plan used the idempotency-key index and seeks. Both appeared in the fresh growing database. This observation alone does not justify forcing a plan or adding an index; the later plan already uses the existing index.
- Query Store runtime recorded 4,887 update executions versus 4,892 successful EF updates and persisted results. Treat this aggregate export as a diagnostic snapshot, not an exact audit source. No missing persistence is inferred from that difference.

## File-growth observation and collection limitation

The first export recorded `FileGrowthStatus=unavailable` because the running helper had a PowerShell argument-continuation error in its optional trace probe. The helper was corrected. After cleanup, a read-only default-trace query filtered to this run's unique generated database found one 64 MiB log-growth event lasting 6.666 ms; the sanitized result is preserved separately in `file-growth-followup.json`. The original export was retained unchanged. This event does not explain a multi-second pause, and no such pause occurred in this run.

An initial setup attempt also rejected a 30-second Query Store flush setting before any load was sent; its generated database was removed. The successful run used 60 seconds. No normal-database or server-wide settings were changed.

## Interpretation and next step

The previous diagnostic located one long observation inside the result-save scope, but this run cannot identify its root cause retrospectively. Client elapsed time includes work beyond SQL execution, and aggregate server observations cannot be matched one-to-one to requests. Do not advertise the earlier delay as fixed or claim a production latency guarantee. Keep this mode available for a recurrence; avoid speculative SQL tuning and repeated identical runs without a new hypothesis.

The next delivery milestone is a bounded shutdown/recovery verification followed by CI and project documentation. This diagnostic completes the current investigation tooling, not the unresolved intermittent-latency finding.

## Sharing and validation

Only reviewed summaries are included. Raw logs, SQL text, plan XML, connection strings and parameter values remain excluded. The normal API readiness check returned 200 after the run, port 5181 was released, and the isolated database's absence was independently verified. Script parsing and the non-test-database rejection guard passed. No C# behavior changed in this commit, so the .NET suite was not rerun; the preceding instrumentation commit had 133 passing tests.

For measurement semantics see the [load-test instructions](../../README.md#optional-sql-latency-diagnostic).
