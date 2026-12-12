# Single-writer ownership of the SQL journal

## Problem and scope

A single channel consumer serializes commands inside one process. It cannot prevent two processes from independently recovering the same history into different books and then appending commands based on stale state. API and Worker previously relied on an operational instruction to run only one owner.

The SQL-backed engine now acquires an exclusive SQL Server application lock **before recovery** and holds it on the **same server session that reads and writes the journal**. A competing startup fails immediately; it does not replay history, start a consumer or publish a ready engine. No database migration, NuGet package, Redis service, leader election or distributed consensus protocol is introduced.

The current model has one physical journal, `dbo.OrderCommands`, per database. Its lock identity is database + `public` database principal + `MatchEngine:dbo.OrderCommands:writer`. Different databases have independent journals/locks. There is intentionally no configurable lock name: changing the resource while addressing the same journal would defeat exclusion. Multiple books/tables inside one database are not an existing supported journal-partitioning feature.

## Lifecycle

1. `OrderEngine.StartAsync` validates its options and cancellation token.
2. If the store implements `IOrderEngineOwnership`, it awaits acquisition and retains the returned asynchronous lease. `SqlOrderCommandStore` implements this interface; in-memory stores need no change or SQL connection.
3. SQL acquisition requires a closed connection, no existing DbContext transaction, and an EF execution strategy without retries. The store can be assigned to an engine only once.
4. The dedicated connection uses `Pooling=false`, `ConnectRetryCount=0`, `MultipleActiveResultSets=false` and `Enlist=false`. An explicit non-retrying SqlClient provider replaces any configured connection retry provider.
5. EF explicitly opens and pins that connection. On that session, `sp_getapplock` requests `Exclusive`, `Session`, `public`, `LockTimeout=0`. Any negative result raises SQL error 51001 and fails startup. SQL session and database IDs are captured as explicit SQL `int` values, along with the client connection identity.
6. Only after acquisition succeeds does `OrderBookRecovery.RestoreAsync` read commands and repair missing keyed results. All of its SQL operations use the pinned ownership session and guards described below.
7. The consumer starts after successful recovery. Startup cancellation or recovery failure closes the acquired session; no partially recovered engine is returned.
8. Normal stop closes admission, drains accepted requests including result persistence, and only then ends the nonpooled SQL session. `Completion` and `StopAsync` include ownership cleanup. Failure also closes admission through the existing fail-stop path and releases the session after the consumer exits.

Closing the nonpooled physical session releases its session locks; cleanup does not rely on returning a connection to a pool or successfully issuing another SQL command to a dead server. API `EngineHostedService` already awaits startup before publishing `_engine`, and already retains the context during a cancelled shutdown wait; those behaviors are preserved. Worker now waits for ownership/recovery in `StartAsync`, even though .NET 10 runs `BackgroundService.ExecuteAsync` in the background. Neither host reports successful engine startup before recovery.

## Binding lock ownership to SQL commands

A separate heartbeat/lock connection would be unsafe: it could die while the data connection remains usable. This design does not use one.

`MatchEngineDbContext` installs stateless interceptors. During the owned session, every EF reader, scalar and nonquery command:

- Requires the original open `SqlConnection` and unchanged client connection identity.
- Requires the lease to remain active; a detected close/change permanently invalidates it.
- Uses an explicit non-retrying SqlCommand provider.
- Executes a guard followed by the actual statement in **one SQL batch on that connection**:

```sql
IF @@SPID <> <acquired-session-id> OR DB_ID() <> <acquired-database-id>
    OR ISNULL(APPLOCK_MODE('public', N'MatchEngine:dbo.OrderCommands:writer', 'Session'), 'NoLock') <> 'Exclusive'
    THROW 51002, 'SQL journal ownership was lost.', 1;
-- The original EF statement follows in this same batch.
```

The expected IDs are captured integers, not request input. The server guard checks the current session's lock, not whether some other session owns it. If SQL terminates this session, its batch cannot continue on a new session. A reconnect cannot retain the original ownership guard state.

SQL error 51002 latches ownership loss. All store methods check the engine lease before performing more work; loss, release or failed acquisition cannot turn the original store back into a standalone writer. EF connection-opening interception rejects reopening a protected connection. Even manually reopening the underlying SqlConnection cannot revive its latched lease. Enabling/changing a connection retry provider during a session is rejected by the client guard. There is no automatic reacquisition path.

Acquisition/recovery must use a new store/context after a failure or stop. Retry-capable EF execution strategies are rejected rather than silently replaying writes or recovery under different connection state.

## Low-level storage and maintenance

Standalone `SqlOrderCommandStore.AppendAsync` and `SaveSubmitResultAsync` also cooperate with the lock. Without an engine lease, writes acquire an exclusive **transaction-owned** lock on the same resource and use that transaction's connection. A live session owner blocks these writes as well. Owned engine writes keep their existing session lock and do not acquire another lifetime lock.

Standalone append locking is integrated at EF's asynchronous SavingChanges boundary. Earlier SaveChanges validation/failure interceptors can fail without requiring SQL, preserving the existing metrics test double. The transaction is committed only after successful save and is disposed on save failure/cancellation. Result updates use an explicit write scope. If a caller already owns a transaction, the store neither commits nor disposes it; its application lock lasts until the caller completes that transaction. Do not leave such a transaction open when starting an engine.

Read-only standalone queries are permitted. `OrderBookRecovery` remains usable by existing offline tests/tools, but direct standalone recovery is not an engine startup or an online read-only audit: it can repair results. Online recovery must run through `OrderEngine.StartAsync` with its enclosing ownership lease. Keep maintenance/reconciliation and schema changes offline.

Store decorators that hide the SQL store must forward `IOrderEngineOwnership`. The crash-probe decorator now does so. The interface is an explicit lifecycle contract, not an attempt to inspect arbitrary decorator internals. A custom store/decorator that omits this contract is not a supported SQL engine implementation.

## Safety guarantees

- Cooperating API/Worker engines cannot simultaneously own the same SQL journal.
- A losing instance does not recover or become ready; errors are surfaced rather than waiting indefinitely or falling back to unprotected operation.
- Recovery reads and missing-result writes are protected before they begin.
- After detected ownership loss, the old store is terminal. Server-side guards prevent a newly issued journal append/result update on a session without the lock, including while a successor owns it.
- Domain validation, idempotency payload comparison/results, price-time priority, FIFO and bounded single-consumer behavior are unchanged.
- Accepted work is drained before release during cooperative shutdown. Expiring the API host's shutdown wait does not release ownership/context while the consumer is still working.
- OS process termination needs no client finally block: SQL releases ownership when it ends the disconnected session. A successor performs recovery before accepting commands.

## Limits and deployment requirements

- This is a cooperative SQL protocol, not a table permission boundary. Arbitrary direct SQL/DbContext DML, old binaries without the protocol, hostile interceptors, or administrative manipulation can bypass advisory locks. Stop all old writers before deploying this change; restrict journal write credentials and run migrations/maintenance offline.
- Deploy against one authoritative writable SQL database. Database copies, restored backups, separate SQL primaries or split-brain replication do not share this lock manager. This provides no distributed consensus, replicated fencing token or automatic failover.
- Lock ownership is checked when SQL commands execute, not by a second concurrent heartbeat. SQL may retain a disconnected session during a network partition. Contenders then remain unavailable rather than taking over unsafely. There is no bounded takeover-time guarantee.
- Readiness reflects completed startup and the consumer's last observed state. Idle connection loss or administrative lock release can remain unobserved until the next SQL operation; memory-only snapshots may still be served meanwhile. A subsequent write/lookup fails and the existing API monitor shuts the host down. Readiness is not a real-time proof of remote session liveness.
- A command already committed before session termination remains in the journal. Connection loss may make its outcome uncertain to the caller. It must retry through the recovered engine using the same idempotency key/payload. Ownership does not make append, matching and result persistence one transaction.
- Contexts/stores remain single-consumer objects. Do not share their connections with concurrent application code, change databases, manually release/reacquire locks, close them behind the engine, or inject retry policies. Tests intentionally violate these rules to verify rejection, not to provide supported recovery operations.
- Stop an engine before disposing its context. Direct owners must await `StopAsync`/`Completion`; the API and Worker already do so. Do not suppress cleanup failures.

## Alternatives considered

| Alternative | Reason not selected |
| --- | --- |
| Separate session holding only the lock | Can lose ownership independently while the writer connection keeps working. |
| Session lock on an ordinary pooled connection | Returning it to the pool is not an explicit lifetime contract; reconnect/session-reset behavior risks separation from the book. |
| Transaction lock held for the entire engine lifetime | Requires a long-running transaction, delaying commit/visibility and retaining database resources. |
| Per-command locking only | Does not serialize recovery/book ownership; two independent books could alternate stale writes. |
| Automatic reconnect/reacquire | Would resume a stale book without a mandatory new recovery boundary. |
| Redis/distributed infrastructure | Adds another authority and failure model without improving this single SQL journal's session binding. |

## Cost

Each running SQL engine retains one nonpooled connection. Startup adds an acquisition batch. Each owned EF SQL batch gains a small server ownership check and client checks, but no separate per-command heartbeat round trip. SQL command-prefix construction and write-scope objects add some managed allocation; no latency/allocation improvement is claimed. Standalone writes add transaction/lock work. In-memory matching and non-ownership stores execute no SQL ownership code. Benchmarks were not used as a claim of improved matching performance; no performance optimization is part of this task.

## Verification

- New `EngineOwnershipLifecycleTests` cover acquire-before-recovery, startup failure cleanup, and release only after accepted work drains using an in-memory lifecycle test double.
- New `SqlJournalOwnershipTests` cover concurrent contenders, API readiness, Worker startup rejection, successful successor recovery, separate databases, nonpooling/retry configuration, EF retry rejection, raw writer exclusion, graceful drain, explicit release, server `KILL`, manual close/reopen, and rejected submit/cancel/idempotent retry after loss.
- Existing OS-process crash tests now additionally assert that the paused child blocks another owner before termination, then recover/retry in a fresh process after killing it. Existing assertions remain intact.
- The existing SaveChanges failure/metrics test remains SQL-free and unchanged.

Local verification on 2026-12-12 used SDK 11.0.100 targeting net10.0 and disposable SQL Server LocalDB 17.0.4025.3 instances with the existing migrations:

- Release solution build: zero errors; three existing NU1900 vulnerability-feed connectivity warnings.
- Initial focused in-memory regression run: 64 passed.
- Targeted ownership/lifecycle/shutdown/process-crash run: 17 passed before adding the extra lost-keyed-retry/cancel cases.
- Full Release suite after corrections: **296 passed, zero failed, zero skipped**, 27 seconds reported test duration. This comprises 281 existing cases and 15 new cases, including the strengthened crash cases.
- Final verification after removing the redundant SQL text-marker guard shortcut: **296 passed, zero failed, zero skipped**, 21 seconds reported test duration. Release build again succeeded with the same three existing NU1900 warnings.
- An intermediate implementation run failed (226 passed, 70 failed). It exposed that resetting SqlClient's retry provider to null returns a default non-retry provider object, and that acquiring SQL before a pre-save failure interceptor broke a SQL-free test double. Both were corrected without changing existing assertions: explicit non-retry provider identity is retained and standalone append acquisition happens at the saving boundary. Earlier session-ID conversion failures were corrected with explicit SQL integer conversion.

Raw TRX/logs remain ignored under `loadtests/results/sql-ownership/` (`ownership-memory.trx`, `ownership-targeted-fixed.trx`, `ownership-full.trx`, `ownership-full-fixed.trx` and `ownership-final.trx`). No secrets are added to tracked configuration. All verification instances are disposable; cleanup stops/deletes only generated instances and leaves the normal developer LocalDB instance alone. GitHub CI for these uncommitted changes is not claimed as executed.

SQL `KILL` tests require an administrative integration-test account; LocalDB runs as its owner. The production application does not issue `KILL` or need that privilege.

## SQL Server references

- [sp_getapplock: session/transaction owners, database scope and return codes](https://learn.microsoft.com/en-us/sql/relational-databases/system-stored-procedures/sp-getapplock-transact-sql)
- [APPLOCK_MODE: current owner and database-scoped lock mode](https://learn.microsoft.com/en-us/sql/t-sql/functions/applock-mode-transact-sql)
- [SqlClient connection options, pooling and ConnectRetryCount](https://learn.microsoft.com/en-us/dotnet/api/microsoft.data.sqlclient.sqlconnection.connectionstring)
- [Explicit non-retrying SqlClient provider](https://learn.microsoft.com/en-us/dotnet/api/microsoft.data.sqlclient.sqlconfigurableretryfactory.createnoneretryprovider)
