# Price-level count workloads

Engine implementation: `4aa76cc` (sorted price levels). The two new benchmark classes use 1,000 resting sells, equally distributed over 1, 10, 100 or 1,000 price levels. Preparation and input-order creation occur in GlobalSetup. Each measured operation includes reinsertion and cyclic-index advancement. GlobalCleanup verifies total book size, best-level size, FIFO head and unique active IDs.

The reports were copied from the user's completed DefaultJob runs. Their runtime and machine metadata are preserved. They were not rerun for documentation; a Release build of the benchmark project passed with zero warnings and errors. Power, temperature and background activity were not recorded.

| Levels | Orders per level | Match and restore mean | Match allocation | Cancel and restore mean | Cancel allocation |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 1,000 | 131.2 ns | 408 B | 65.58 ns | 112 B |
| 10 | 100 | 133.4 ns | 440 B | 68.26 ns | 112 B |
| 100 | 10 | 147.6 ns | 488 B | 75.53 ns | 112 B |
| 1,000 | 1 | 230.7 ns | 664 B | 136.82 ns | 240 B |

With 1,000 levels, consuming/cancelling the only order removes the best level, and reinsertion recreates it. With fewer levels, the best level stays populated. Therefore the final row changes both tree size and level lifecycle; this is not an isolated lookup-complexity experiment. The cancel-and-restore cycle takes about 2.09 times as long in the final row as in the first; the match-and-restore cycle takes about 1.76 times as long.

Measured allocation is per operation, not retained memory. No allocation profiler was used to attribute all bytes to individual objects. The workloads always act at the best sell price; they do not cover random cancellation, sell-side matching, sweeping several levels, API latency or production throughput. No old-implementation run of these new scenarios is available, so these reports alone do not establish a cross-implementation speedup.

- [Matching report](Matching.md)
- [Cancellation report](Cancellation.md)
