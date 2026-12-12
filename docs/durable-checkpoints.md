# Durable checkpoints and incremental recovery

## Purpose and format

Startup previously replayed every historical command, even when few orders remained active. The API's limited snapshot cannot be used for recovery because it omits orders. The new `OrderBookCheckpoint` is a separate, complete, versioned contract.

Version 1 contains `LastAppliedSequenceNumber`, `CreatedAtUtc`, `FormatVersion`, complete `BuyOrders`/`SellOrders`, and each order's `OrderId`, `OriginalQuantity`, `RemainingQuantity`, `LimitPrice`, `Side` and zero-based `FifoPosition` within its price level. Export follows best-price order and linked-list FIFO. It copies values into read-only collections without retaining mutable resting-order references; it never calls `GetSnapshot()`.

`OrderBook.RestoreCheckpoint` builds a fresh book directly through the existing resting-node/index insertion path. It does **not** call Submit or match restored orders. It validates version, sequence, nondefault UTC time, lists, order primitives through the Order constructor, remaining-quantity bounds, correct sides, unique active IDs, price ordering, contiguous FIFO positions and an uncrossed book. It copies input containers and publishes no partial book on failure. An empty sequence-zero state is supported in the domain; durable SQL checkpoints require an existing positive journal boundary.

## Safe boundary and serialized creation

The existing `IOrderCommandStore.AppendAsync` signature remains unchanged. Optional `IOrderCheckpointStore` adds sequenced append and checkpoint methods. SQL implements it; old non-SQL stores need no SQL dependency. Decorators must forward this capability when creation is enabled, as the crash probe now does.

The single consumer processes a new command as follows:

1. Preserve existing validation and idempotency lookup semantics.
2. Append and obtain the actual SQL-generated sequence after SaveChanges completes.
3. Apply the command to the book.
4. Persist the required keyed result.
5. Advance the fully applied sequence, requiring strict increase.
6. When due, export and await checkpoint persistence before completing the request or processing another command.

A successful idempotent retry neither appends nor advances the cadence. Valid unknown cancellations do count. Frequency counts newly applied commands, not identity arithmetic; rolled-back identity gaps are tested. Counts restart after startup and successful checkpoints. Owned appends reject caller-owned transactions, avoiding provisional identities. Legacy standalone transaction semantics remain unchanged; such returned identities are provisional until the caller commits and cannot establish an engine checkpoint boundary.

Export, validation, serialization and save pause the consumer. No book mutation can interleave. A checkpoint failure leaves the processor fail-stopped, even though the triggering command/result may already be durable. Keyed callers must retry after recovery if their response is uncertain. Ownership still spans recovery and accepted-work draining; it is released only after the consumer finishes.

## SQL durability

Migration `20261212113906_AddDurableOrderBookCheckpoints` adds append-only `OrderBookCheckpoints` rows: identity ID, sequence, version, UTC timestamp, JSON payload and a 32-byte SHA-256 checksum. Metadata duplicated in the payload must agree with the row envelope.

Saving requires the owned SQL session and no caller-owned transaction. SQL verifies that the boundary exists and no keyed submit at or before it has a null ResultJson. The complete payload, hash and metadata are inserted together in one SaveChanges operation; there is no separately committed header or incomplete order collection. The single-writer protocol prevents cooperating writes between validation and insertion. Failed/uncommitted inserts are not valid checkpoints.

The new `IX_OrderCommands_UnresolvedSubmit` index is filtered to keyed submits with null results, keyed by sequence and includes ResultJson for SQL Server's IS NULL filtered-index behavior. This supports the boundary probe; actual optimizer selection is not guaranteed.

Journal and idempotency rows are never deleted. Checkpoint rows also accumulate: retention and compaction are explicitly outside this task. The checksum detects changed payload bytes, not maliciously forged state. Trusted, immutable journal history is assumed; checkpoint recovery intentionally does not deserialize/re-audit the certified prefix. Arbitrary historical DML or cross-database checkpoint copying is unsupported. Full replay remains available for controlled audits.

## Recovery, fallback and metrics

SQL ownership is acquired before checkpoint selection or journal replay. Committed candidates are read newest-first by ID; engine-created checkpoints advance in journal order. Only one complete payload is fetched at a time to avoid prefetching many large books.

Unsupported versions, checksum/metadata errors, invalid state, absent boundaries and unresolved prefix results reject that candidate. Recovery tries earlier candidates, then full replay if none is valid. SQL connectivity/ownership errors and invalid journal commands are surfaced; they are not disguised as successful fallback. Rejected rows are neither deleted nor repaired.

After restoration, only journal rows with sequence greater than the checkpoint boundary are replayed. Missing tail results are repaired before returning the engine. The prefix unresolved-result check is repeated on load, preventing a checkpoint from hiding an identified missing result. Historical non-null result JSON is not fully re-audited; preserving journal integrity remains an operating requirement.

Old idempotency results remain in SQL, so retries preceding the checkpoint return their original results without applying the order again. They are not copied into a checkpoint cache.

`RestoreStateAsync` returns `RecoveredOrderBook` with the final applied sequence and `RecoveryStatistics`: mode, checkpoint sequence, replayed count, rejected checkpoint count and elapsed duration. `RestoreAsync` retains its book-only signature. `RestoreStateAsync(useCheckpoints: false)` forces full replay; use ownership for online SQL audits because recovery may repair results.

`matchengine.recovery.duration` records seconds with bounded `mode`/`outcome` tags through the existing Persistence meter and Prometheus integration. Startup logs expose mode, counts and duration. `save_checkpoint` persistence timing includes validation, serialization and SQL; whole-request timing also includes export. IDs/sequences are not metric labels.

## Configuration and migration

API and Worker configure creation with:

```json
{ "EngineCheckpoint": { "EveryCommands": 1000 } }
```

`0` disables new checkpoint creation but still permits recovery from existing checkpoints. Negative values are rejected. Existing library `OrderEngine.StartAsync` calls default to 0 for compatibility; API/Worker default to 1000. Enabling creation for a store without the optional capability fails before startup.

Stop all writers and apply the migration before starting against an existing database. Set `MATCHENGINE_SQL_CONNECTION` outside tracked files, following the existing local instructions:

```powershell
dotnet ef database update --project MatchEngine.Persistence --startup-project MatchEngine.Persistence --configuration Release
```

The normal developer database was **not** migrated during this task. Verification used disposable databases only. Missing checkpoint schema is a startup error, not corrupt-data fallback. No new NuGet dependency was added; the study reuses Runtime/Persistence through project references.

## Tests and verification

- `OrderBookCheckpointTests`: full export beyond the API limit, both sides, partial fill/FIFO, invalid/empty state, a gated checkpoint that prevents subsequent mutation/shutdown, actual sequence gaps, retry cadence and fail-stop/recovery repair.
- `SqlCheckpointTests`: full/incremental equality, suffix application, removed orders staying removed, old keyed retries, corruption/older/full fallback, unresolved-result rejection/repair and real rollback identity gaps.
- `CheckpointCrashRecoveryTests`: processes killed before result persistence, after checkpoint INSERT but before COMMIT, and after committed checkpoint save. A test-only dirty read proves the uncommitted row exists; after termination it must be absent. Production uses no dirty reads.
- Existing process-crash assertions remain. The decorator forwards ownership and checkpoint capability.
- Existing invariant sequences restore from checkpoints every 17 commands, continue matching and compare subsequent trades/state with the independent reference model, including index/level consistency.
- `CheckpointRecoveryMetricsTests` verifies duration units and bounded success/error tags.
- An isolated API integration test verifies that the initial startup recovery duration is exported before any order request; it passed both alone and in the full suite.

```powershell
dotnet build MatchEngine.slnx -c Release
dotnet test MatchEngine.Tests -c Release --no-build --filter "FullyQualifiedName~Checkpoint|FullyQualifiedName~OrderBookPropertyTests|FullyQualifiedName~EngineCrashRecoveryTests"
dotnet test MatchEngine.Tests -c Release --no-build
```

Final local verification on 2026-12-12: **333 passed, zero failed, zero skipped** (296 existing cases plus 37 new cases), including SQL/API, ownership, invariant and OS-process crash tests. The final run reported 31 seconds. Release build succeeded with zero errors and the existing three NU1900 vulnerability-feed connectivity warnings. `migrations has-pending-model-changes` confirmed the model matches the migration snapshot. Local EF CLI 10.0.0 still emits its tooling-version warning against EF 10.0.15; packages/tooling were not upgraded in this task.

Raw evidence is ignored under `loadtests/results/checkpoints/` and `loadtests/results/sql-ownership/`, including `checkpoints-targeted.trx` (83 passed), `checkpoints-crash.trx` (25 passed), `checkpoint-final-schema.trx` (332 passed before the exporter test), `checkpoint-exporter.trx` (1 passed), `checkpoint-complete.trx` (333 passed) and study JSON. GitHub CI execution is not claimed. Temporary SQL instances/databases were removed; the developer's normal LocalDB instance was not stopped/deleted.

## Actual measurements

The opt-in [CheckpointStudy](../MatchEngine.Benchmarks/CheckpointStudy.cs) ran in Release on .NET 10.0.15, Windows, 16 logical processors and a dedicated SQL Server LocalDB 17.0.4025.3 instance with the final migration. No concurrent test suite ran during measurement. Ownership acquisition is outside recovery timing; selection/validation/replay is inside.

Datasets have 100/1,000 persistent sell orders and lower-price buy/sell pairs that match completely, keeping resting state constant. Commands are unkeyed: keyed correctness is tested, but keyed-result overhead is not measured here. Bulk setup is outside timing, checks command ordering and obtains the boundary from actual generated sequences. Both recovery paths verify the same IDs, FIFO ordering and remaining quantities.

One warm-up per path precedes five alternating measured runs. This is a warm-cache local experiment with small samples and uncontrolled machine conditions, not a latency/capacity guarantee.

| Journal commands | Active orders | Tail commands | Full recovery mean | Incremental mean | Full allocation | Incremental allocation |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2,100 | 100 | 200 | 18.81 ms | 4.67 ms | 2.01 MiB | 0.48 MiB |
| 21,000 | 1,000 | 2,000 | 157.90 ms | 31.42 ms | 19.77 MiB | 4.29 MiB |

Checkpoint export + validation + serialization + SQL, five measured runs after warm-up:

| Active orders | JSON UTF-8 payload | Checkpoint write mean | Managed allocation/write |
| ---: | ---: | ---: | ---: |
| 100 | 13,923 B | 2.40 ms | 127.18 KiB |
| 1,000 | 139,024 B | 7.18 ms | 971.48 KiB |

Each matched-request sample first places a temporary buy below the persistent asks, then times the sell that matches it. Resting state after the timed match stays constant. Timing includes channel, append, matching and any due checkpoint; it excludes HTTP and the setup buy. Five warm-up cycles precede 50 measured matched requests per interval. Interval 10 checkpoints every fifth timed request because each cycle journals two commands. Interval 1 also checkpoints the untimed setup buy.

| Active orders | EveryCommands | Request mean | Observed p95 | Mean managed allocation |
| ---: | ---: | ---: | ---: | ---: |
| 100 | 0 | 0.75 ms | 0.97 ms | 25,197 B |
| 100 | 10 | 1.03 ms | 2.82 ms | 50,770 B |
| 100 | 1 | 2.48 ms | 3.47 ms | 147,892 B |
| 1,000 | 0 | 0.95 ms | 1.37 ms | 24,568 B |
| 1,000 | 10 | 3.72 ms | 7.88 ms | 181,807 B |
| 1,000 | 1 | 6.83 ms | 12.66 ms | 946,009 B |

Allocation is the process-wide `GC.GetTotalAllocatedBytes(true)` difference around awaited work, including continuations and possible unrelated runtime work. It is **not peak/retained heap, native/SQL Server memory, GC pause time or a leak measurement**. UTF-8 payload bytes are not SQL nvarchar/log/disk consumption. No cold-start, confidence-interval, load, HTTP or p99 guarantee follows from these samples. Cadence cases run in fixed order 0, 10, 1, so cache/background effects can confound comparisons. Default cadence 1000 was not benchmarked. Earlier runs differed; no change in timing is attributed solely to an index or code change.

The observed trade-off is fewer historical commands applied during recovery versus increased latency/allocation on checkpoint-producing requests. The matching algorithm itself is not claimed to be faster.

Reproduce with an external SQL environment variable and permission to create disposable databases:

```powershell
dotnet run --project MatchEngine.Benchmarks -c Release -- --checkpoint-study loadtests/results/checkpoints/checkpoint-study.json
```

The study creates/migrates/deletes GUID-named databases; it does not seed the configured database. Existing BenchmarkDotNet commands still work. The sanitized [raw final report](benchmarks/checkpoint-study.json) contains all samples and method notes, without connection strings/order payloads.

## Limits, alternatives and files

Recovery remains proportional to checkpoint state plus suffix and validation queries. Export/restoration/hash/JSON processing allocate complete payload buffers and nodes; large books can pause the consumer. There is no peak-memory or hard startup/request-time bound. Retention, compaction, automatic schema/version conversion and background checkpoint pipelines remain out of scope. SQL failures still fail-stop. The [ownership operating contract](sql-journal-ownership.md) remains mandatory.

A limited API snapshot was rejected because it loses state. Restoring through Submit was rejected because it rematches orders and can reorder/change quantities. Async concurrent serialization/save was rejected for this implementation to preserve the straightforward single-consumer boundary. A normalized header/order-row schema would need a multirow atomic protocol and more SQL work; one versioned payload row is sufficient here. Extending the base append interface would break unrelated stores; the optional capability preserves them.

Changed groups:

- Domain: `OrderBookCheckpoint.cs`, `OrderBook.cs`, `RestingOrder.cs`.
- Persistence: `IOrderCheckpointStore.cs`, `OrderBookCheckpointEntity.cs`, serializer, recovery statistics, recovery, processor, SQL store, DbContext, persistence metrics, migration/designer/model snapshot.
- Runtime/hosts: `OrderEngine.cs`, `EngineCheckpointOptions.cs`, API hosted service/Program/appsettings, Worker/appsettings.
- Tests: four new test classes, `Infrastructure/CheckpointTestStore.cs`, invariant runner and CrashProbe.
- Measurements/docs: Benchmark project references/Program/`CheckpointStudy.cs`, raw report, this document and README files.

Suggested commit: `feat: add durable order book checkpoints and incremental recovery`

## Changed file manifest

- [MatchEngine.Api/Hosting/EngineHostedService.cs](../MatchEngine.Api/Hosting/EngineHostedService.cs)
- [MatchEngine.Api/Program.cs](../MatchEngine.Api/Program.cs)
- [MatchEngine.Api/appsettings.json](../MatchEngine.Api/appsettings.json)
- [MatchEngine.Benchmarks/CheckpointStudy.cs](../MatchEngine.Benchmarks/CheckpointStudy.cs)
- [MatchEngine.Benchmarks/MatchEngine.Benchmarks.csproj](../MatchEngine.Benchmarks/MatchEngine.Benchmarks.csproj)
- [MatchEngine.Benchmarks/Program.cs](../MatchEngine.Benchmarks/Program.cs)
- [MatchEngine.Benchmarks/README.md](../MatchEngine.Benchmarks/README.md)
- [MatchEngine.CrashProbe/Program.cs](../MatchEngine.CrashProbe/Program.cs)
- [MatchEngine.Persistence/Diagnostics/PersistenceMetrics.cs](../MatchEngine.Persistence/Diagnostics/PersistenceMetrics.cs)
- [MatchEngine.Persistence/IOrderCheckpointStore.cs](../MatchEngine.Persistence/IOrderCheckpointStore.cs)
- [MatchEngine.Persistence/MatchEngineDbContext.cs](../MatchEngine.Persistence/MatchEngineDbContext.cs)
- [MatchEngine.Persistence/Migrations/20261212113906_AddDurableOrderBookCheckpoints.Designer.cs](../MatchEngine.Persistence/Migrations/20261212113906_AddDurableOrderBookCheckpoints.Designer.cs)
- [MatchEngine.Persistence/Migrations/20261212113906_AddDurableOrderBookCheckpoints.cs](../MatchEngine.Persistence/Migrations/20261212113906_AddDurableOrderBookCheckpoints.cs)
- [MatchEngine.Persistence/Migrations/MatchEngineDbContextModelSnapshot.cs](../MatchEngine.Persistence/Migrations/MatchEngineDbContextModelSnapshot.cs)
- [MatchEngine.Persistence/OrderBookCheckpointEntity.cs](../MatchEngine.Persistence/OrderBookCheckpointEntity.cs)
- [MatchEngine.Persistence/OrderBookRecovery.cs](../MatchEngine.Persistence/OrderBookRecovery.cs)
- [MatchEngine.Persistence/OrderCommandProcessor.cs](../MatchEngine.Persistence/OrderCommandProcessor.cs)
- [MatchEngine.Persistence/RecoveryStatistics.cs](../MatchEngine.Persistence/RecoveryStatistics.cs)
- [MatchEngine.Persistence/Serialization/OrderBookCheckpointSerializer.cs](../MatchEngine.Persistence/Serialization/OrderBookCheckpointSerializer.cs)
- [MatchEngine.Persistence/SqlOrderCommandStore.cs](../MatchEngine.Persistence/SqlOrderCommandStore.cs)
- [MatchEngine.Runtime/EngineCheckpointOptions.cs](../MatchEngine.Runtime/EngineCheckpointOptions.cs)
- [MatchEngine.Runtime/OrderEngine.cs](../MatchEngine.Runtime/OrderEngine.cs)
- [MatchEngine.Tests/CheckpointCrashRecoveryTests.cs](../MatchEngine.Tests/CheckpointCrashRecoveryTests.cs)
- [MatchEngine.Tests/CheckpointRecoveryMetricsTests.cs](../MatchEngine.Tests/CheckpointRecoveryMetricsTests.cs)
- [MatchEngine.Tests/Infrastructure/CheckpointTestStore.cs](../MatchEngine.Tests/Infrastructure/CheckpointTestStore.cs)
- [MatchEngine.Tests/OrderBookCheckpointTests.cs](../MatchEngine.Tests/OrderBookCheckpointTests.cs)
- [MatchEngine.Tests/Properties/OrderBookInvariantRunner.cs](../MatchEngine.Tests/Properties/OrderBookInvariantRunner.cs)
- [MatchEngine.Tests/README.md](../MatchEngine.Tests/README.md)
- [MatchEngine.Tests/SqlCheckpointTests.cs](../MatchEngine.Tests/SqlCheckpointTests.cs)
- [MatchEngine.Worker/Worker.cs](../MatchEngine.Worker/Worker.cs)
- [MatchEngine.Worker/appsettings.json](../MatchEngine.Worker/appsettings.json)
- [MatchEngine/OrderBook.cs](../MatchEngine/OrderBook.cs)
- [MatchEngine/OrderBookCheckpoint.cs](../MatchEngine/OrderBookCheckpoint.cs)
- [MatchEngine/RestingOrder.cs](../MatchEngine/RestingOrder.cs)
- [README.md](../README.md)
- [docs/benchmarks/checkpoint-study.json](../docs/benchmarks/checkpoint-study.json)
- [docs/durable-checkpoints.md](../docs/durable-checkpoints.md)

References: [EF Core transaction behavior](https://learn.microsoft.com/en-us/ef/core/saving/transactions), [SQL Server IS NULL filtered-index covering consideration](https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/performance/filtered-index-with-column-is-null).
