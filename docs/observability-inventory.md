# Observability inventory (before this change)

Reviewed EngineMetrics, PersistenceMetrics, queue/processor/recovery code, Grafana provisioning,
SqlDiagnostics.ps1 and the existing snapshot/write/comparison/overload reports.

| Requested signal | Existing source | Decision |
| --- | --- | --- |
| Queue waiting | `matchengine.request.wait.duration` | Reuse; creation-to-dequeue includes admission wait. |
| Queue processing | `matchengine.request.processing.duration`, processed counter | Reuse; includes matching, persistence and due checkpoints. |
| Admission rejects | `matchengine.requests.admission.rejected` | Reuse bounded request.type/reason labels. |
| SQL append | persistence operation duration, operation=`append_command` | Reuse; client elapsed, not server-only time. |
| Idempotency lookup | same histogram, `find_submit` / `find_submit_result` | Reuse both operations. |
| Result persistence | same histogram, `save_submit_result` | Reuse. |
| Checkpoint save | same histogram, `save_checkpoint` | Reuse SQL save duration. Add `matchengine.checkpoint.duration` for the distinct full export/serialization/save boundary. |
| Recovery | `matchengine.recovery.duration`, RecoveryStatistics | Reuse; startup/export already tested. |
| Queue depth / pending admissions | Private channel/counter only | Add observable gauges, no ID labels. |
| Active orders / price levels | Private book structures only | Publish counts from consumer; never enumerate book on scrape thread. |
| Pure matching time | Not separated from processing | Add a stage duration excluding SQL. |
| GC / heap / allocation / thread pool | .NET 10 built-in `System.Runtime`, not subscribed | Subscribe to native meter; do not create duplicate runtime counters. |
| Cross-channel traces | No ActivitySource/trace exporter configured | Add explicit ActivityContext capture/consumer parentage and bounded stage spans. |

Existing reports reproduced 4–5-second POST outliers and narrowed one pause to result persistence.
The later Query Store diagnostic did not reproduce it. Aggregate SQL plans/waits do not establish
that the earlier delay was a missing index. No index/cache/batching/persistence tuning is authorized
by this evidence. New capture must separate observed correlation from root-cause attribution.
