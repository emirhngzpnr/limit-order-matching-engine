# First comparison attempt (not fully verified)

All four k6 phases completed with zero HTTP/check failures. The wrapper then exited with code 1 because its phase summaries used OrderedDictionary objects with a property filter that produced an empty total. The journal-count validation was not reached. Cleanup reported that the generated database was removed. This attempt must not be described as a fully verified run.

The aggregator was corrected to use PSCustomObject phase records, and the full comparison was rerun. These original summaries are preserved, including the 10-user phase's 4,408.544 ms maximum POST latency. Its p95 was 15.700 ms and p99 34.418 ms, illustrating why percentiles alone can conceal a small number of long requests. The generator visibly paused progress late in that phase; that observation alone does not identify a cause.

Do not discard this attempt or treat a later lower maximum as proof that the outlier was fixed. No dedicated tracing or SQL wait-event capture was enabled. The workload was closed-loop on a shared development machine, with no dedicated warm-up.
