# Baseline: 2026-12-09

These reports were produced by the initial benchmark harness against core commit `92458c1` (`Add bounded order book snapshots through the command queue`). The harness is introduced by the change containing this baseline. Reports were copied from existing local runs; documenting them did not rerun the measurements.

## Recorded environment

| Item | Value from generated reports |
| --- | --- |
| BenchmarkDotNet | 0.15.8 |
| OS | Windows 11, 10.0.26300.9974 |
| CPU | AMD Ryzen 7 7435HS, reported 3.10 GHz |
| Cores | 8 physical, 16 logical |
| SDK | .NET SDK 11.0.100 |
| Target / measured runtime | net10.0 / .NET 10.0.15 |
| JIT | X64 RyuJIT x86-64-v3 |
| Job | DefaultJob, Release build, MemoryDiagnoser enabled |

The SDK used to build the harness and the runtime used to execute it are different version numbers; both are recorded above. Power mode, temperature, background load and other machine conditions were not captured, so timing differences between separate runs require care.

## Original generated summaries

- [Empty book creation and buy submission](EmptyBook.md)
- [Matching and restoration](Matching.md)
- [Head/tail cancellation and restoration](Cancellation.md)
- [Limited snapshots](Snapshot.md)

The empty-book run also displayed a `MultimodalDistribution` warning in its console output (`mValue = 2.97`). Its 83.14 ns mean should be read alongside the 15.35 ns standard deviation and the warning. The generated Markdown summary does not include that console warning.

## Observations, not guarantees

- Matching/restoration increased from 648.0 ns at 100 resting sells to 4,056.3 ns at 1,000, with 768 B allocated in both cases.
- Tail cancellation/restoration increased from 203.15 ns to 1,641.37 ns. Head cancellation/restoration increased from 76.80 ns to 193.24 ns. All four cases allocated 360 B.
- At snapshot limit 10, increasing each side from 100 to 1,000 orders increased time from 1.778 us to 14.641 us and allocation from 4.66 KB to 32.78 KB.
- These results identify size-sensitive operations in this implementation. They do not establish where end-to-end API time is spent or attribute costs to individual instructions.

See the [benchmark methodology](../../README.md) for measured boundaries and reproduction commands. Preserve this baseline when adding results for a later implementation.
