# Idempotency-stage timing diagnostic

Base revision: `7365883`, with the persistence-stage instrumentation introduced in this change. No matching or SQL query behavior was intentionally optimized. The 5/10/20-user Compare profile was rerun against a fresh database and its own Release/net10.0 API process on port 5181. The generator, SQL Server and monitoring share a development machine; there is no controlled warm-up, random phase order or CPU/GC/server-wait tracing. This is a diagnostic run, not evidence of a performance fix.

## Added scopes

| Operation | Included work |
| --- | --- |
| `append_command` | Existing command SaveChangesAsync call |
| `find_submit` | Keyed command query and mapping |
| `find_submit_result` | Keyed result query, deserialization and validation |
| `save_submit_result` | Serialization, conditional update and affected-row validation |

Argument checks are outside these scopes. Missing records are successful lookups, while rejecting an overwrite is an error. These elapsed client-operation durations include EF, connection, network and scheduling effects; they are not isolated SQL Server execution times. The workload always uses new keys, so `find_submit_result` is covered by automated tests but is not expected in this load run. Recovery batch reads and in-memory matching have no new separate metric.

## Client observations

| VUs | Completed buy/cancel cycles | POST mean | POST p95 | POST p99 | POST max | DELETE p95 | DELETE max |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 5 | 690 | 10.786 ms | 17.919 ms | 26.331 ms | 307.175 ms | 12.869 ms | 27.005 ms |
| 10 | 1,306 | 20.102 ms | 26.954 ms | 42.214 ms | 1,863.607 ms | 15.472 ms | 1,856.560 ms |
| 20 | 2,799 | 7.847 ms | 16.633 ms | 44.154 ms | 63.251 ms | 15.158 ms | 62.202 ms |

All HTTP/check thresholds passed, but the 10-user phase still had a long tail. No latency acceptance threshold was configured. The smaller maxima in some phases must not be presented as a fix for the earlier 4-5-second observations. A single-user matching probe then completed all 10 workflows.

## Server correlation

The cumulative near-completion queries in `prometheus-observation.json` found:

- `save_submit_result`: 1 measurement above one second.
- `append_command` and `find_submit`: 0 measurements above one second.
- Submit processing: 1 measurement above one second; cancel processing: 0.
- Queue waiting: 7 submit and 2 cancel measurements above one second.

This narrows the reproduced pause to the result-save scope, with other callers waiting behind the single consumer. It does not prove that the SQL update itself, serialization, GC, scheduling, I/O, locking or statistics caused the pause. It also cannot retroactively attribute earlier uninstrumented outliers. The next targeted investigation is the result-save operation and database/client execution evidence, not a speculative order-book rewrite.

The scrape counters aligned with 9,620 appends, 4,815 keyed lookups and 4,815 result saves. SQL verification confirmed 4,815 submits, 4,805 cancels, and 4,815 saved keyed results. The final book was empty and the generated database was removed.

## Automated validation and files

133 .NET tests passed in Release. New tests cover successful/missing lookups, result round-trip, rejected overwrite, connection failures with preserved exceptions, operation tags, and endpoint export. The fake connection interceptor fails before network access; success paths use a uniquely named SQL test database.

- `orders-concurrent-vus5-summary.json`, `orders-concurrent-vus10-summary.json`, `orders-concurrent-vus20-summary.json`: original client summaries.
- `orders-matching-summary.json`: sequential correctness probe.
- `write-verification.json`: journal counts and cleanup status.
- `prometheus-observation.json`: expressions, evaluation time and observations. The last scrape may precede the last requests; this is not per-request tracing.

All preserved results were reviewed for credential-related fields. Connection strings, headers, detailed build/API logs and generated target files remain outside Git.
