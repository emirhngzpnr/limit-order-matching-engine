# Linked list and ID index measurements

Core changes relative to `170f3a8`: replace per-side lists with linked lists and index active IDs to their linked-list nodes. Cancellation and full fills remove both entries; duplicate active IDs are rejected before matching. Matching still searches orders by price, and snapshots still sort orders.

The benchmark harness is unchanged. Reports were copied from the user's completed DefaultJob runs; no benchmarks were rerun for this document. The reports include runtime and machine metadata. Power, temperature and background activity were not recorded.

## Comparison with the initial baseline

Times are means from separate runs, not universal latency guarantees. Matching and cancellation include reinsertion. See the [initial reports](../2026-12-09/README.md) for variation and the scenario definitions in the [benchmark guide](../../README.md).

| Scenario | Parameters | Initial mean | ID index mean | Initial allocation | ID index allocation |
| --- | --- | ---: | ---: | ---: | ---: |
| Create book and submit buy | Empty book | 83.14 ns | 101.7 ns | 480 B | 720 B |
| Match buy and restore | 100 orders | 648.0 ns | 828.5 ns | 768 B | 832 B |
| Match buy and restore | 1,000 orders | 4,056.3 ns | 6,012.1 ns | 768 B | 832 B |
| Cancel head and restore | 100 orders | 76.80 ns | 106.84 ns | 360 B | 360 B |
| Cancel tail and restore | 100 orders | 203.15 ns | 96.21 ns | 360 B | 360 B |
| Cancel head and restore | 1,000 orders | 193.24 ns | 118.81 ns | 360 B | 360 B |
| Cancel tail and restore | 1,000 orders | 1,641.37 ns | 94.75 ns | 360 B | 360 B |
| Snapshot | 100 per side, limit 10 | 1.778 us | 2.187 us | 4.66 KB | 4.66 KB |
| Snapshot | 100 per side, limit 100 | 5.121 us | 5.692 us | 11.69 KB | 11.69 KB |
| Snapshot | 1,000 per side, limit 10 | 14.641 us | 18.877 us | 32.78 KB | 32.78 KB |
| Snapshot | 1,000 per side, limit 100 | 17.613 us | 22.317 us | 39.81 KB | 39.81 KB |

The 1,000-order tail cancellation cycle improved by about 17.3 times. Creation, matching and snapshot means increased. This is a cancellation optimization with measured tradeoffs, not an improvement to every operation.

Per-operation allocation excludes book setup for the populated scenarios. It does not measure retained memory for the dictionary and linked-list nodes. Matching uses one price level here; add varied-price scenarios when evaluating a price-level structure without replacing this comparable scenario.

## Original reports

- [Empty book](EmptyBook.md)
- [Matching](Matching.md)
- [Cancellation](Cancellation.md)
- [Snapshot](Snapshot.md)
