# Test execution and shutdown/recovery coverage

## Continuous integration

[Build and test](../.github/workflows/ci.yml) runs on pushes to `main`, pull requests and manual dispatch. It restores and builds the entire solution in Release, then runs the full test project, including SQL and API integration tests. Benchmarks and k6 load tests are not executed by CI; shared runner timings are unsuitable for comparing the local performance baselines.

The workflow uses the Windows 2025 hosted runner's SQL Server LocalDB runtime. It creates a disposable `MatchEngineCi` instance with Windows authentication, applies the existing migrations to a clean base database, and removes the instance during cleanup. Some original persistence tests expect the base database schema to exist; other integration tests create and remove their own uniquely named databases on the same instance. No developer SQL address, password, Grafana secret or GitHub repository secret is needed.

The runner installs the .NET 10 SDK and EF CLI 10.0.15, matching the current EF package version. A CI-only `global.json` selects the latest installed stable .NET 10 feature band so a newer preinstalled SDK does not take precedence; it does not change your local SDK selection. Keep the CLI version aligned when upgrading EF. Action references are pinned to reviewed commit SHAs; SDK servicing updates and hosted runner image updates still apply. This is a functional build/test check, not a fully frozen environment.

Test results are retained as a `test-results-<attempt>` TRX artifact for seven days, including when tests fail. A build/setup failure may produce no TRX file; inspect the failed step in that case. The job has read-only repository permissions, does not deploy, and does not push changes. A newer run for the same ref cancels an older run. The 20-minute job timeout bounds runner use, not engine shutdown latency.

After pushing the workflow, open the repository's **Actions → Build and test** page. All steps must be green; running these commands locally does not prove GitHub executed the workflow. Requiring this check before merging is a separate repository ruleset/branch-protection setting and is not enabled by adding the YAML file.

Preparation was checked locally with a Release build of the full solution and all 134 tests against a newly created, migrated LocalDB instance, which was deleted afterward. That local check used the installed SDK 11 targeting net10.0 and EF CLI 10.0.0. The first [GitHub run for revision e49a2f6](https://github.com/emirhngzpnr/limit-order-matching-engine/actions/runs/48558106869) subsequently passed the workflow's SDK 10 / CLI 10.0.15 setup, restore, build, migration, full test, artifact and cleanup steps. YAML and embedded PowerShell syntax were also checked locally. Existing local NU1900 vulnerability-feed connectivity warnings were not suppressed.

Sources: [Windows runner image](https://github.com/actions/runner-images/blob/main/images/windows/Windows2025-Readme.md), [setup-dotnet](https://github.com/actions/setup-dotnet), [LocalDB](https://learn.microsoft.com/en-us/sql/database-engine/configure-windows/sql-server-express-localdb).

## Local execution

For durable checkpoint state, incremental/full replay equivalence, corruption fallback and process termination during checkpoint INSERT/COMMIT, see [durable checkpoints](../docs/durable-checkpoints.md). SQL tests apply the new migration to isolated databases. Existing invariant tests also continue from restored checkpoint state.

For SQL single-writer session ownership, API/Worker contention, ownership-loss rejection and process-termination coverage, see [SQL journal ownership](../docs/sql-journal-ownership.md). `SqlJournalOwnershipTests` requires disposable-database and SQL `KILL` privileges; `EngineOwnershipLifecycleTests` requires no SQL. Existing crash tests also verify exclusion while the child is paused.

For deterministic model-based order book properties, replay invariants, seed reproduction and counterexample shrinking, see [order book property tests](../docs/order-book-properties.md). Run only `OrderBookPropertyTests` without SQL; these supplement the existing example and integration suites.

For the poison-command validation/recovery behavior and historical-journal diagnostics, see [the design and verification note](../docs/poison-command-prevention.md). The new test groups are `SubmitValidationTests`, `PoisonCommandProcessorTests`, `PoisonCommandRuntimeTests` and `PoisonCommandSqlTests`; existing crash tests are unchanged.

Run from the repository root, with `MATCHENGINE_SQL_CONNECTION` set in the same terminal. SQL integration tests create and remove uniquely named databases; the configured account must have the corresponding permissions. Keep real connection strings outside tracked files and avoid publishing raw test logs.

```powershell
dotnet test MatchEngine.Tests -c Release
```

If the normal API is running and locking shared output DLLs, use a separate ignored output directory:

```powershell
$testOutput = Join-Path (Get-Location) 'loadtests/results/shutdown-tests'
dotnet test MatchEngine.Tests -c Release "-p:OutDir=$testOutput/"
```

To run only the shutdown/restart scenario, append:

```powershell
--filter "FullyQualifiedName~EngineShutdownRecoveryTests"
```

## Controlled shutdown while persistence is in flight

`Host_DrainsAcceptedRequestsAndRestoresStateAndResultsAfterRestart` exercises the actual HostedService, channel, processor, SQL command store, migrations and recovery. It creates a fresh database and two separate generic Host instances. It does not start HTTP listeners or touch the normal API database.

1. Start the first Host with an empty journal. Submit a sale of 5 at 100 with an idempotency key.
2. A test-only EF `DbCommandInterceptor` pauses immediately before the first journal INSERT. `TaskCompletionSource` signals that the write has reached this point; there are no sleeps or assumptions about machine speed.
3. Submit a buy of 2 at 100 and a snapshot query. These enter the channel while the consumer waits on the first write.
4. Start Host shutdown. Readiness must become false immediately. The engine and shutdown tasks must remain incomplete, and new submit/cancel/snapshot requests must be rejected, including through a previously obtained engine reference.
5. Release the INSERT. The accepted sale, buy and snapshot must finish before shutdown completes. The result must contain one trade of 2, and the snapshot must contain the original sale with 3 remaining.
6. Start a new Host and DbContext against the same test journal. Recovery must restore that sale's ID, price, original quantity and remaining quantity. Resubmitting the same buy/key must return its saved trade without reducing the remaining quantity again.
7. After both Hosts stop, independently verify exactly the two original journal records and their saved results. Snapshots, recovery and the retry must not add journal commands. Delete the generated database in `finally`.

The gate is always released in cleanup, including after a failed assertion. Time limits fail a stuck test; they are not latency targets or proof of a bounded shutdown time.

## Scope of this evidence

This validates cooperative engine draining and a clean in-process restart with real SQL persistence. It does not test SIGKILL/power loss, an OS process restart, HTTP response delivery during web-server shutdown, or cancellation after the Host shutdown deadline. A request is accepted here when its channel write completes; a caller waiting for capacity is covered separately by `Queue_WaitsWhenFullAndRejectsBlockedWriteOnCompletion`.

`EngineHostedService.StopAsync` now uses the caller's cancellation token to limit waiting, with a shared drain/cleanup task that owns context disposal. The clean-shutdown test above still validates the no-timeout case. Do not describe it as a hard real-time or unconditional lossless-shutdown guarantee.

## Backpressure and shutdown wait cancellation

`StopAsync_RejectsCapacityWaiterButDrainsAcceptedRequests` starts an engine with capacity 1 and blocks its first store append. A second request fills the channel; a third waits outside it. Shutdown must reject the third with `ChannelClosedException` while remaining incomplete for the first two. Releasing the append lets exactly the accepted two finish, in order. The blocking store is an in-memory test double; this test establishes admission semantics, not SQL performance or HTTP overload capacity.

`StopAsync_CancelsDeadlineWaitWithoutDisposingActiveContext` uses real SQL and the first-INSERT gate. It first signals `ApplicationStopping` while one keyed sale is processing and a keyed buy is queued, verifying that readiness and new admission close even before the hosted service's `StopAsync` is called. It then cancels that method's shutdown token. The stop waiter must throw `OperationCanceledException` without completing the engine or disposing its DbContext. A later stop call must join the pending drain. Once SQL is released, both results must persist, the context must be disposed exactly once, and subsequent stop calls must reuse the completed task. A tracking context/factory verifies disposal; there are no sleeps to guess cancellation timing.

The test signals token cancellation explicitly rather than waiting 30 seconds. It validates the `IHostedService` cancellation contract, not actual elapsed OS process exit, web-server shutdown ordering or HTTP response delivery. The API's configured Host timeout is a shared cooperative budget. The engine may still be processing after a stop waiter is cancelled, and the process may terminate before cleanup or all accepted work finishes. Only SQL-recorded commands can be recovered; callers with uncertain POST outcomes must retry with the same key/payload.

References: [Hosted-service shutdown](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/hosted-services?view=aspnetcore-10.0), [Task.WaitAsync](https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.task.waitasync).

## Bounded queue admission wait

`QueueAdmissionTests` fills a channel before starting its consumer and verifies timed-out submit, cancellation and snapshot writes are rejected. It then starts the consumer and opens capacity before closing admission; rejected writes must not run later. A capacity-opening test verifies a waiting writer can succeed. Another test admits a writer that was initially blocked, keeps processing paused beyond its admission budget, and verifies the accepted task still completes normally when released. A subsequent admission timeout provides the elapsed-budget signal, without sleeping or asserting exact millisecond timing. Invalid timer durations are rejected.

`QueueAdmissionApiTests` tests real HTTP responses and SQL state for buy, sell, cancellation and snapshot overload. It pauses the first SQL INSERT, fills the only channel slot through the engine, and issues a further HTTP request. It verifies 503 ProblemDetails, `Retry-After: 1`, engine readiness, no delayed command append after capacity opens, and successful POST retry/duplicate retry with the original key. Timeout cases use capacity 1 and a 100 ms admission budget. Waiter-limit cases also occupy the single admission-wait reservation with a snapshot and use a long budget; the HTTP request must be rejected while that snapshot is still pending, then the snapshot completes after SQL is released. Normal API defaults remain 1,000 channel slots, 100 pending admission reservations and 250 ms. These are controlled saturation conditions, not a calibrated latency benchmark or proof of maximum HTTP concurrency.

The token is supplied to `ChannelWriter.WriteAsync`, not a timeout wrapper around the entire command task. Cancellation removes a write waiting for capacity; a successfully admitted request continues waiting for its result outside the admission scope. If acceptance wins a race with deadline expiry, the request remains accepted. No thread is forcibly stopped and no SQL operation is cancelled by this policy.

Run this group with:

```powershell
dotnet test MatchEngine.Tests -c Release --filter "FullyQualifiedName~QueueAdmission"
```

References: [ChannelWriter.WriteAsync cancellation](https://learn.microsoft.com/en-us/dotnet/api/system.threading.channels.channelwriter-1.writeasync?view=net-10.0), [503 and Retry-After semantics](https://www.rfc-editor.org/rfc/rfc9110.html#section-15.6.4).

`AdmissionWaiterLimitTests` separately verifies immediate rejection for submit/cancel/snapshot calls when the waiting area is full, reservation reuse after successful admission, timeout and channel closure, and validation before recovery. A concurrent case starts 32 admission attempts against a full channel and a wait limit of 4; exactly four can wait, and only those plus the initially accepted request are processed once the consumer starts. These tests use an in-memory store and a long budget where timing is not the subject. Immediate rejection is checked through completed tasks, not a wall-clock millisecond threshold.

```powershell
dotnet test MatchEngine.Tests -c Release --filter "FullyQualifiedName~AdmissionWaiterLimitTests|FullyQualifiedName~QueueAdmissionApiTests"
```

## Admission rejection metrics

`AdmissionMetricsTests` runs in the non-parallel metrics collection. Six cases cover submit/cancel/snapshot crossed with timeout/waiter-limit rejection. Each verifies exactly one counter increment with exactly the bounded `request.type` and `reason` tags, and verifies rejected work does not add to the processed-request count. A separate case confirms channel closure is not recorded as overload. The API saturation cases also belong to this collection because they read process-wide meters: `/metrics` must export exactly one rejection with the expected request type/reason and without the request's idempotency key. Exact workload totals are also verified in the isolated-process load runner.

## Forced process termination and missing-result repair

`EngineCrashRecoveryTests` adds two theory cases for `ProcessTermination_RepairsMissingResultAndPreventsDuplicateFill`:

| Boundary | What completed before the child signals the parent |
| --- | --- |
| `AfterAppend` | The buy command's SQL append completed; the processor has not yet applied it to the book. |
| `BeforeSaveResult` | The command was appended and matching completed in memory; submission-result persistence has not begun. |

Both use a uniquely named `MatchEngineTest_Crash_<GUID>` database containing a sale of 5 at 100. The test-only `MatchEngine.CrashProbe` console project starts a real `OrderEngine` and delegates storage to the real SQL store. A small store decorator pauses only the target buy of 2 at the selected boundary, signals `CRASH_READY:<boundary>` through stdout, and waits for termination. No delay is used to guess the timing, and no crash switches are added to production components.

The parent independently checks that both commands are present and the buy's `ResultJson` is null. It then calls `Process.Kill(entireProcessTree: true)` on its own child handle and waits for a nonzero exit; the child does not call `StopAsync` or dispose its engine/context. Another independent SQL read verifies the result is still missing after termination.

A second child process starts a fresh engine, replays with batch size 1, and retries the buy using the same key/payload with a different candidate order ID. The test verifies the original buy ID and trade, the same sale ID with 3 remaining before and after retry, successful recovered-engine shutdown, the repaired result in SQL, and exactly two journal commands. Child processes are reaped before the generated database is removed, including on test failure.

The test project references the probe so ordinary solution/test builds include its DLL. Children run with `dotnet exec`, using the test assembly's runtimeconfig/dependency graph; there is no recursive build or `dotnet run` inside a test. Connection details and command inputs are passed through child environment variables, not command-line arguments. Probe output contains only control markers/recovery data, and failure output contains only the exception type. The probe rejects database names outside the isolated crash-test prefix.

Run both cases with:

```powershell
dotnet test MatchEngine.Tests -c Release --filter "FullyQualifiedName~EngineCrashRecoveryTests"
```

These tests exercise OS process termination and a fresh process using the same SQL journal. SQL Server stays running throughout. They do not prove durability under power loss or server/storage failure, do not interrupt an in-flight commit, and do not test HTTP response delivery. The earlier `RestoreAsync_RepairsMissingResultAndMakesRetrySafe` test remains useful for targeted recovery behavior without spawning processes.

## Observability behavior

`ObservabilityTests` uses a blocked fake store to assert buffered depth, pending admissions, published
order/level counts, shutdown cleanup and independent parent contexts across the channel. It also verifies
URL sanitization. `CheckpointRecoveryMetricsTests` covers full checkpoint timing on success/failure while
preserving fail-stop behavior. The SQL-backed `OrdersApiTests` verify the native runtime/queue Prometheus
export before any orders and an HTTP traceparent propagated through queue, matching and SQL stage spans.
The existing randomized invariant runner checks published order and price-level counts after every command.
These tests use the existing xUnit infrastructure; no new testing dependency is required.
