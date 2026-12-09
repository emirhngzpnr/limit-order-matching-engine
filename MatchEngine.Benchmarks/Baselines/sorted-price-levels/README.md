# Sorted price levels measurements

Core changes relative to `059d818`: sorted dictionaries of prices, linked-list FIFO within each price level, and the existing ID-to-node index. Empty levels are removed after cancellation or full execution. Matching selects the best level; snapshots traverse ordered levels without sorting all resting orders. Buy/sell getters now return price priority followed by FIFO within a price.

Reports were copied from the user's completed DefaultJob runs. The benchmark harness is unchanged. Environment metadata is in each report; power, temperature and background activity were not recorded. These separate-run measurements are workload-specific, not production capacity or p99 latency.

## Comparison with linked lists and ID index

Matching and cancellation include reinsertion. Allocation means managed bytes allocated per operation, excluding populated-book setup; it is not retained book memory.

| Scenario | Parameters | Previous mean | Price levels mean | Previous allocation | Price levels allocation |
| --- | --- | ---: | ---: | ---: | ---: |
| Create book and submit buy | Empty book | 101.7 ns | 81.82 ns | 720 B | 768 B |
| Match buy and restore | 100 orders | 828.5 ns | 122.5 ns | 832 B | 408 B |
| Match buy and restore | 1,000 orders | 6,012.1 ns | 132.3 ns | 832 B | 408 B |
| Cancel head and restore | 100 orders | 106.84 ns | 60.50 ns | 360 B | 112 B |
| Cancel tail and restore | 100 orders | 96.21 ns | 52.98 ns | 360 B | 112 B |
| Cancel head and restore | 1,000 orders | 118.81 ns | 66.96 ns | 360 B | 112 B |
| Cancel tail and restore | 1,000 orders | 94.75 ns | 53.19 ns | 360 B | 112 B |
| Snapshot | 100 per side, limit 10 | 2,187 ns | 935.4 ns | 4.66 KB | 2.55 KB |
| Snapshot | 100 per side, limit 100 | 5,692 ns | 7,478.1 ns | 11.69 KB | 18.02 KB |
| Snapshot | 1,000 per side, limit 10 | 18,877 ns | 972.8 ns | 32.78 KB | 2.64 KB |
| Snapshot | 1,000 per side, limit 100 | 22,317 ns | 7,076.6 ns | 39.81 KB | 18.11 KB |

At 1,000 orders, the matching-and-restore cycle is about 45.4 times faster than the immediately preceding version. The snapshot at 100 orders per side and limit 100 regressed in both mean time and allocation. Empty-book allocation also increased. Do not describe this as an improvement to every operation or as zero allocation.

Matching and cancellation currently use one populated price level, which remains present throughout the measured cycles. They do not measure many-price traversal or removal/recreation of empty levels. Snapshots use distinct prices, so price-level count equals order count per side. A follow-up benchmark should vary price-level count independently and include level churn. Additional per-level objects also require a retained-memory measurement before making total-memory claims.

## Original reports

- [Empty book](EmptyBook.md)
- [Matching](Matching.md)
- [Cancellation](Cancellation.md)
- [Snapshot](Snapshot.md)
- [Previous version](../linked-list-id-index/README.md)
- [Initial baseline](../2026-12-09/README.md)
