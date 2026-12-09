# Core performance benchmarks

BenchmarkDotNet scenarios for the in-memory matching engine. This project references only `MatchEngine`; SQL persistence, command queueing, idempotency processing, HTTP and telemetry are outside the measurements.

## Run

Run these commands from the solution directory, without a debugger, with the API and Worker stopped:

```powershell
dotnet build -c Release
dotnet run -c Release --project MatchEngine.Benchmarks -- --filter "*EmptyBookBenchmarks*"
dotnet run -c Release --project MatchEngine.Benchmarks -- --filter "*MatchingBenchmarks*"
dotnet run -c Release --project MatchEngine.Benchmarks -- --filter "*CancellationBenchmarks*"
dotnet run -c Release --project MatchEngine.Benchmarks -- --filter "*SnapshotBenchmarks*"
```

Use `--job short` only for an initial smoke run. Record the job configuration when comparing results. SQL connection settings are not needed.

## What each operation measures

| Scenario | Included in one measured operation | Prepared outside the measurement |
| --- | --- | --- |
| `CreateBookAndSubmitBuy` | Create an empty book and submit one non-matching buy | The immutable input order and its ID |
| `MatchBuyAndRestoreBook` | Match one buy, reinsert the consumed sell, and advance the cyclic index | 100 or 1,000 resting sells at one price, and input orders |
| `CancelHeadAndRestoreBook` | Cancel the current first sell, reinsert it, and advance the cyclic index | Resting sells and their IDs |
| `CancelTailAndRestoreBook` | Cancel the last sell and reinsert it at the end | Resting sells and their IDs |
| `GetSnapshot` | Produce both sorted, limited sides of the book | 100 or 1,000 orders **per side**, with distinct, non-crossing prices |

Matching and cancellation measurements include reinsertion. They are not isolated `Submit` or `Cancel` timings. Reinsertion keeps the book size stable across invocations. Orders are reused only after removal, so there are no duplicate resting IDs. Cleanup checks verify book size and, where applicable, order/ID invariants.

Snapshot measurements vary the per-side limit independently between 10 and 100. The book is not mutated. The result limit bounds returned orders; it does not bound all work or temporary memory needed to inspect and order the source.

## Interpret results

- `Mean`, `Error` and `StdDev` describe the measured operation. A cycle containing two submissions must not be presented as the latency of one submission.
- `Allocated` is managed allocation per operation, not total process memory, live book size or evidence of a memory leak. Setup allocations are outside the measured operation.
- Different scenario types perform different work. Compare the same scenario, parameters, runtime and job before and after a change.
- These are microbenchmarks, not API capacity, production p99 latency or a zero-allocation guarantee. The price distributions and book sizes cover a limited workload.
- Retain warnings and measurement variation; do not turn one run into a universal speed claim.

Generated files under `BenchmarkDotNet.Artifacts/` are ignored by Git. Selected reports are intentionally preserved under `Baselines/` with their environment and scope.

## Recorded baseline

- [2026-12-09 baseline](Baselines/2026-12-09/README.md)
- [Linked list and ID index comparison](Baselines/linked-list-id-index/README.md)
- [Sorted price levels comparison](Baselines/sorted-price-levels/README.md)

Sorted price levels now preserve FIFO within each level. Add varied-price matching and cancellation workloads before drawing broader conclusions; the existing scenarios and reports remain available for comparison. Runtime metrics and controlled API load are later steps.
