# Order book properties and reproducible randomized testing

## Purpose and scope

Example tests cover known scenarios but cannot efficiently enumerate interactions between price priority, FIFO, partial fills, cancellation, index cleanup and replay. This suite supplements all existing tests with stateful, model-based property checks. No production behavior, public API, persistence schema or package dependency is changed.

The suite uses the existing xUnit 2 integration instead of adding FsCheck. A small domain-specific generator and deletion shrinker are sufficient for the finite command model here; no general property-testing framework is being introduced. This avoids a new dependency and its adapter/version maintenance. The trade-off is that automatic value shrinking and general arbitrary-type generation are not provided.

## Test files

- `MatchEngine.Tests/OrderBookPropertyTests.cs`: xUnit seed matrix, coverage guards, edge sequences and test-support self-checks.
- `MatchEngine.Tests/Properties/ReferenceOrderBook.cs`: independent arrival-ordered list model and value projections for comparisons.
- `MatchEngine.Tests/Properties/OrderScenario.cs`: deterministic command/ID generation, failure-sequence formatting and shrinking.
- `MatchEngine.Tests/Properties/OrderBookInvariantRunner.cs`: command execution, quantity accounting, per-step properties and replay comparison.
- `MatchEngine.Tests/Properties/OrderBookStructure.cs`: test-only private-structure inspection.

## Independent reference model

The reference model stores active orders in one arrival-ordered list. Every match scans the entire list, selects the best compatible price, and retains the earliest entry on a price tie. Filled entries and cancellations are removed from that list. It does not use `OrderBook`, `RestingOrder`, `PriceLevel`, the production ID index, or production matching/replay helpers to calculate expected results.

Production and reference trades are compared as ordered `(BuyId, SellId, Price, Quantity)` values after every submission. Full active order sequences are compared by price priority and arrival order, including original quantity and remaining quantity. These comparisons verify both which resting order wins and that the execution price is the resting order's price.

## Reproducible scenarios

The fixed matrix contains eight seeds (`0`, `1`, `42`, `20261212`, `-1`, `int.MinValue`, `int.MaxValue`, `8675309`) and five shapes:

| Shape | Bias |
| --- | --- |
| Mixed | Both sides, nearby crossing and noncrossing prices, submissions and cancellations |
| DenseFifo | All prices at 100 to exercise arrival priority and partial fills within one level |
| SparsePrices | Wide gaps between prices and many distinct levels |
| CancellationHeavy | More cancellations, including unknown and previously removed IDs |
| Sweep | Larger incoming quantities to exercise multi-order fills |

Each combination has 256 commands: 40 independent sequences and 10,240 generated commands before replay. Targeted generation uses the reference model's current state to choose some crossing/partial-fill submissions and active cancellations; it never uses production state to decide what should happen.

The generator uses an explicitly defined 32-bit LCG and explicit little-endian GUID construction. It does not depend on `Guid.NewGuid()`, system time, or `System.Random` implementation details. Each random case asserts that it actually observed trades from both incoming sides, partial active quantities, successful cancellations and unknown cancellations, preventing silently trivial campaigns. Observed coverage counts are included in xUnit output.

Additional deterministic scenarios cover:

- Both-side sweeps across six price levels with four FIFO orders per level and worse prices arriving first.
- Cancelling a partially filled order, cancelling it again, reusing its inactive ID, and reusing a fully filled ID.
- Positive price and quantity boundaries, including `int.MaxValue`, using `long` in the independent conservation ledger.
- Empty history, deterministic generation and shrinker behavior.

Generated random IDs are fresh within each random sequence. Explicit ID-reuse cases protect the domain's active-only uniqueness semantics; the tests do not impose lifetime uniqueness. Reuse starts a new quantity-accounting lifecycle after the prior lifecycle has already passed its checks.

## Invariants checked after every command

| Property | Check |
| --- | --- |
| Valid active quantity | `0 < RemainingQuantity <= Quantity` |
| No overfill or lost quantity | Per lifecycle: original quantity equals executed quantity + cancelled quantity + active remainder; each trade updates both participants |
| Valid trades | Positive quantity, known buy/sell identities, correct sides, incoming order participates |
| Limit compatibility | Sell limit <= execution price <= buy limit |
| Best price and FIFO | Exact ordered trade and active-state comparison with the independent full-scan reference |
| Cancellation | Boolean result matches reference; cancelled lifecycles cannot rest or trade again |
| Unique active IDs | No duplicate across the complete buy/sell snapshots |
| Uncrossed resting book | Best buy < best sell whenever both sides are nonempty |
| Index/level consistency | Node identities, index keys/count, price/side placement, nonempty levels, linked-list ownership, previous/next traversal count and tail |
| Snapshot consistency | Limited snapshots equal the corresponding prefix of full snapshots |
| Deterministic replay | Incremental `ApplyCommand` reproduces cumulative trades and per-step state; bulk `Replay` and split `Replay`/`Apply` reproduce final state and valid internal structures |

Full snapshots use `GetBuyOrders`/`GetSellOrders`, avoiding the public limited-snapshot cap when checking active state.

The structure adapter uses reflection only inside the test assembly. Three negative tests deliberately remove index entries, add an orphaned index entry or remove price levels to verify that the adapter detects inconsistencies. No `InternalsVisibleTo`, debug endpoint or public production inspection method is added. Private field/property renames require updating this adapter and fail visibly rather than skipping verification.

## Failure diagnostics and shrinking

The test output always includes the seed, scenario shape and original command count. On an invariant failure, the runner:

1. Retains the prefix ending at the failing command (or the whole history for a final replay failure).
2. Removes successively smaller chunks while preserving the same failure category.
3. Repeats single-command deletion until no deletion preserves that category.
4. Re-executes the reduced sequence to confirm reproduction.
5. Throws an xUnit failure containing the original and reduced failure details and a copyable `OrderCommand[]` initializer with explicit IDs.

The result is **deletion-1-minimal for the reported property**. It is not guaranteed to be the globally shortest sequence and does not minimize numeric values. Preserving the failure category prevents a different exception caused by removing prerequisite commands from replacing the original counterexample. The shrinker runs only on failure and has a deterministic removal order.

To reproduce a reported seed, locate the corresponding row in the xUnit theory output or temporarily run that seed/shape through the generator in a focused regression test. For exact reproduction independent of generator changes, paste the emitted command initializer into a regression test and call `OrderBookInvariantRunner.Run(commands)` from the test assembly. Keep a discovered counterexample as an explicit regression before changing the algorithm.

## Execution

From the repository root, the focused suite requires no SQL connection, Docker, network access or new package restore:

```powershell
dotnet build MatchEngine.slnx -c Release --no-restore
dotnet test MatchEngine.Tests -c Release --no-build --no-restore --filter "FullyQualifiedName~OrderBookPropertyTests"
```

The full test suite still requires SQL for existing integration/crash tests. Run it with `MATCHENGINE_SQL_CONNECTION` supplied outside tracked files, following the [existing test instructions](../MatchEngine.Tests/README.md).

## Limits

- Finite deterministic samples are regression evidence, not a proof over all possible histories.
- The reference model and test infrastructure can contain defects; independent representation, explicit boundary cases, coverage guards and support self-checks reduce that risk.
- Properties focus on serialized domain commands. They do not establish concurrency, SQL durability, API idempotency or latency guarantees; existing dedicated suites cover those areas.
- Test-only full scans, snapshots and reflection allocate memory and favor clarity over throughput. No new instructions execute on the production matching path. Benchmarks were not rerun because production code is unchanged and this task makes no performance-improvement claim.

## Verification

Local verification on 2026-12-12 used SDK 11.0.100 targeting net10.0:

- Release solution build: succeeded, zero errors; three pre-existing NU1900 vulnerability-feed connectivity warnings.
- Focused property suite: 50 passed, zero failed/skipped, approximately one second reported test duration.
- The 40 random cases observed 4,657 trades and 860 multi-trade submissions across 10,240 commands; these counts were read from the focused run's captured xUnit output.
- Related domain/runtime suite (new properties, existing order/book examples, validation and poison-command unit/runtime tests): 145 passed, zero failed/skipped.
- First full SQL-backed run: failed and was eventually terminated after the disposable SQL instance stopped responding. Before termination, 256 tests passed and three existing SQL/API/crash cases failed with SQL login/execution timeouts. This was an aborted run, not a successful full suite. Existing test assertions, parallelization and SQL timeouts were not changed.
- Full-suite retry on a fresh instance: **281 passed, zero failed, zero skipped**, 58 seconds reported test duration. This includes all 231 existing cases and all 50 new cases, including unchanged SQL/API and process-crash recovery tests. The successful retry does not resolve or erase the first run's SQL timeout evidence.

Raw local TRX/log evidence is ignored under `loadtests/results/orderbook-properties/`: `property-tests.trx`, `property-domain-runtime.trx`, `property-full.trx` (aborted) and `property-full-retry.trx` (passed). The full-suite retry used a fresh disposable migrated LocalDB instance and a 90-second VSTest hang watchdog with no dump collection; this bounds a stuck test rather than increasing any test/SQL timeout. Both disposable instances were stopped and deleted after their runs. Normal developer databases were not used for this verification. No GitHub CI run is claimed for these uncommitted changes.
