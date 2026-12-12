# Preventing poison commands in the persistent engine

## Problem and technical root cause

Previously, `OrderCommandProcessor.SubmitAsync` appended a command before calling `OrderBook.Submit`. Active-ID validation happened only inside `Submit`. A duplicate waiting order ID therefore caused an argument exception after persistence, left `RequiresRecovery=true`, and stopped the consumer. Replaying the same invalid history could fail again on startup.

`Order` also accepted an empty ID or unsupported side, and an empty cancellation ID could be appended. The existing quantity/price checks already ran before append; those checks are retained. No database migration or dependency change is required.

## Validation ownership and execution order

- `Order` validates immutable values at construction: nonempty ID, positive quantity/limit price, and Buy/Sell side. Primitive checks remain before idempotency lookup, preserving the existing precedence for invalid quantity/price/side. Empty IDs now fail at the same boundary.
- `OrderBook.ValidateSubmit(Order)` checks null and active-ID uniqueness through the existing ID-to-node dictionary. It does not add/remove index entries, reserve an ID, match liquidity, change quantities or traverse/sort price levels.
- `OrderBook.Submit` invokes that same validation method before applying its unchanged matching algorithm, protecting direct callers.
- `OrderBook.ValidateCancel(Guid)` rejects an empty ID and is called before journal append as well as by direct `Cancel`. An unknown nonempty cancellation ID remains valid: it is journaled and returns false without changing the book.

The processor executes a keyed submission as follows:

1. Reject calls on a processor already requiring recovery; validate the immutable order and key/store capability.
2. Perform the existing idempotency lookup with the fail-stop flag set. Lookup failures remain fatal. For an existing key, compare quantity, price and side using the unchanged `HasSamePayloadAs` method; candidate order ID is not part of that comparison.
3. Return an existing saved result or report a payload conflict, clearing the flag in these expected paths. Do not perform active-ID validation on a successful retry. This works even if the original or another candidate ID is currently active. A missing saved result still requires recovery.
4. On a successful lookup miss, clear the flag and call the read-only book preflight. For unkeyed submissions, call preflight directly. Expected validation errors leave the flag false and append nothing.
5. Set the flag before append. Append, apply matching, and persist any keyed result; clear the flag only after the whole operation succeeds.

There is deliberately no blanket `catch (ArgumentException)` that clears the flag: an argument exception during application **after** append is still an unexpected failure and must stop the engine. Fault-injection coverage verifies this distinction.

## Single-consumer consistency and ID semantics

The existing channel consumer awaits each processor operation before taking another request. Therefore no legitimate book mutation occurs between preflight, the awaited SQL append and application. The book/processor remain single-owner objects; direct concurrent mutation or another engine writing the same journal is unsupported. No lock, validation token, unchecked-submit API or second consumer was added.

Application revalidates because `OrderBook.Submit` must remain safe for direct callers. The implementation is shared, not copied. The normal persistent submission performs one additional expected-O(1) dictionary lookup. It does not clone the book or allocate a validation snapshot.

Uniqueness remains scoped to **currently active** orders. Once an order is cancelled or fully filled, its ID may be reused by a new command. No all-history OrderId index, uniqueness query or schema constraint was introduced. Idempotency-key uniqueness and retry payload semantics are unchanged.

Intentional invalid-input compatibility changes: constructing `Order` with an empty ID or invalid side now throws immediately; direct `OrderBook.Cancel(Guid.Empty)` now throws instead of returning false. Active-duplicate exception type and valid-order behavior remain unchanged.

## Existing corrupt history: detection and handling

This change prevents new poison commands through the processor; it does not silently repair, remove or skip existing journal rows. Low-level storage intentionally has no book state and can still append data if the processor is bypassed.

When domain replay raises an `ArgumentException`, recovery stops with:

```text
Journal command at sequence <SequenceNumber> failed domain validation.
```

The original exception is retained as `InnerException`. Startup fails and no partially recovered book is published. SQL/infrastructure errors retain their existing failure behavior. Malformed rows that fail mapping or JSON decoding can fail earlier, while reading a batch; they are not skipped either.

For an existing failure:

1. Preserve the exception, sequence/cursor information and a database backup; keep the engine unavailable and avoid concurrent journal writers.
2. Inspect the identified row and preceding ordered history. The following **read-only** query detects basic invalid fields without exposing result JSON or idempotency keys:

```sql
SELECT SequenceNumber, CommandType, OrderId, Quantity, LimitPrice, Side
FROM OrderCommands
WHERE OrderId = '00000000-0000-0000-0000-000000000000'
   OR IdempotencyKey = '00000000-0000-0000-0000-000000000000'
   OR CommandType NOT IN (1, 2)
   OR (CommandType = 1 AND (
          Quantity IS NULL OR Quantity <= 0
       OR LimitPrice IS NULL OR LimitPrice <= 0
       OR Side IS NULL OR Side NOT IN (0, 1)))
ORDER BY SequenceNumber;
```

3. Active-ID duplication is state-dependent. `GROUP BY OrderId HAVING COUNT(*) > 1` is **not** a corruption test: legitimate ID reuse can appear multiple times in history. Replay the ordered rows into a disposable in-memory book, retaining source sequence numbers, or reproduce startup on an isolated restored copy. Batch size 1 can narrow decode failures.
4. Do not use `RestoreAsync` as a supposedly read-only audit on the live database: it can repair missing keyed results in a valid prefix before encountering a later corrupt command. Use a backup/restored copy for diagnosis and compare any externally observed results.
5. Corrective data migration requires a separate reviewed reconciliation plan. This task provides no automatic delete, skip, quarantine or history-rewrite operation. Do not delete the failing row merely to get startup past it.

## Alternatives and trade-offs

| Alternative | Reason not selected |
| --- | --- |
| Continue validating only after append | Retains the poison-journal failure. |
| Clear recovery on every argument exception | Can conceal an application failure after a durable append. |
| Add a unique database constraint on OrderId | Changes active-only uniqueness into lifetime uniqueness and rejects legitimate reuse. |
| Clone/simulate the entire book for validation | Adds work and allocations when the existing index answers the question. |
| Expose an unchecked application path or validation token | Adds bypass/lifetime complexity to avoid a small second lookup; direct-call safety is easier to retain with one shared validator. |
| Duplicate state checks in persistence | Risks divergent rules; the book owns active-order state. |

## Verification

The new regression was executed before the fix: keyed and unkeyed active duplicates both left two journal records where only one should exist (two expected regression failures). The same scenarios are covered by the corrected unit and SQL tests.

New coverage lives in:

- `SubmitValidationTests`: read-only validation, direct-call invariants, both sides and invalid values.
- `PoisonCommandProcessorTests`: journal prevention, state preservation, continued processing, retry/conflict semantics, fail-stop phases, empty cancellation/key and inactive-ID reuse.
- `PoisonCommandRuntimeTests`: the consumer survives expected validation failures, restarts from clean history and still stops on unexpected persistence failures.
- `PoisonCommandSqlTests`: actual SQL journal/restart assertions, valid ID reuse, corrupt-history sequence diagnostics, a real SQL append failure (missing table), and a real result-write failure (test-only CHECK constraint). Faults are confined to GUID-named disposable databases.
- `Infrastructure/PoisonTestStore`: task-specific recording/fault-injection store for unit/runtime coverage; no production abstraction was added.

Existing tests are preserved. The existing `EngineCrashRecoveryTests` were rerun unchanged, including termination after append and before result persistence. The targeted SQL/crash run passed 18 tests (16 new SQL cases and 2 existing crash cases).

Final local verification on 2026-12-12:

- Release solution build: succeeded, zero errors; three existing NU1900 vulnerability-feed connectivity warnings.
- Full Release test suite: 231 passed, zero failed, zero skipped (38 seconds reported test duration). This includes 62 new cases and 169 existing cases.
- SQL verification used disposable databases on a dedicated SQL Server LocalDB instance, with the existing migrations applied. The instance and databases were cleaned up after execution. The normal developer instance was not stopped or deleted.
- Local TRX evidence is ignored under `loadtests/results/poison-validation/` (`poison-red.trx`, `poison-unit.trx`, `poison-sql-crash.trx`, `poison-full.trx`); it is not committed as public documentation.

## Performance and memory observation

The existing `MatchingBenchmarks.MatchBuyAndRestoreBook` harness was run before and after, without modification:

```powershell
dotnet run -c Release --no-build --project MatchEngine.Benchmarks -- --filter '*MatchingBenchmarks.MatchBuyAndRestoreBook' --job Short --inProcess --artifacts loadtests/results/poison-before
# Repeat after the Release build with artifacts directed to poison-after.
```

| Waiting orders | Before mean | After mean | Before allocated | After allocated |
| ---: | ---: | ---: | ---: | ---: |
| 100 | 168.0 ns | 151.9 ns | 408 B | 408 B |
| 1,000 | 185.5 ns | 158.5 ns | 408 B | 408 B |

Original reports: [before](benchmarks/poison-before.md), [after](benchmarks/poison-after.md).

This is a ShortRun/in-process comparison with three measurement iterations and wide error intervals; it is a regression observation, **not evidence of a statistically established speedup or a performance guarantee**. Inputs are constructed outside measurement; the cycle includes matching and reinsertion, but excludes the processor, its additional preflight lookup, SQL and HTTP. It does not measure the new constructor checks' cost. Managed allocation stayed unchanged in this scenario; retained memory and all workload shapes were not profiled.

## Remaining risks

- Existing corrupt journals need diagnosis/reconciliation; the fix does not make invalid history valid.
- Validation/application consistency depends on the existing single consumer and single journal owner.
- Unexpected failures after append still stop processing by design; application/result persistence is not one atomic SQL transaction.
- The previously documented intermittent SQL latency issue is outside this fix; test success is not a latency guarantee.
- Local verification uses SDK 11 targeting net10.0 and the .NET 10.0.15 benchmark runtime. CI for these uncommitted changes is not claimed as executed.

Suggested commit: `fix: validate orders before journaling to prevent poison commands`
