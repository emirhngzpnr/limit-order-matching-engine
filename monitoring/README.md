# Local monitoring

The API and SQL Server run on Windows. Prometheus and Grafana run as Linux containers in Docker Desktop. Run commands from the repository root.

## Start

1. Start Docker Desktop with Linux containers enabled.
2. Generate the local Grafana password (existing files are preserved):

   ```powershell
   ./monitoring/Initialize-Monitoring.ps1
   docker compose config --quiet
   docker compose up -d
   ```

3. Start the API in a separate terminal with `MATCHENGINE_SQL_CONNECTION` set in that terminal, then run:

   ```powershell
   dotnet run -c Release --project MatchEngine.Api --launch-profile http
   ```

4. Generate a snapshot measurement:

   ```powershell
   Invoke-RestMethod 'http://localhost:5171/order-book?limit=10' | Out-Null
   ```

Prometheus: <http://localhost:9090>. Check the target in the Status/Targets screen or query `up{job="matchengine-api"}` (expected value: `1`). Allow at least one scrape interval after starting the API. A stopped API produces a down target even while the monitoring containers are healthy.

Grafana: <http://localhost:3000>. Username: `admin`. Read the password locally from `.secrets/grafana_admin_password`; do not paste it into chats, screenshots or tracked files. The Prometheus data source and the [MatchEngine Overview dashboard](http://localhost:3000/d/matchengine-overview) are provisioned automatically.

## Dashboard

The dashboard JSON is in `monitoring/grafana/dashboards/matchengine-overview.json`. Its provider reads the mounted files every 15 seconds (polling works with Docker Desktop bind mounts). Additions to Compose mounts require `docker compose up -d`; JSON edits are then picked up automatically. Update the JSON in Git; UI saving is disabled so a container replacement can reproduce the dashboard.

Panels show scrape availability, completed queue requests per second, processing error ratio, estimated recent attempt count, throughput/outcomes, waiting/processing p50-p95-p99, persistence-operation p50-p95-p99, and admission rejections per second. The duration unit is seconds; Grafana scales the display. Rates and histogram quantiles use 1-minute windows; the error ratio and attempt count use 5 minutes. Counter increases are extrapolated and may be fractional.

`matchengine.requests.admission.rejected` exports as `matchengine_requests_admission_rejected_total`. Its labels are `request_type` (`submit`, `cancel`, `snapshot`) and `reason` (`timeout`, `waiter_limit`), plus exporter scope labels. The new **Admission rejections / second** panel groups by both. These attempts did not enter the channel, so they are excluded from processing error ratios, completed-attempt counts and waiting/processing histograms. Invalid HTTP requests, shutdown rejection and client disconnects are outside this counter. An absent series can mean no overload has occurred; do not force it to look like a successful zero-error observation. No order IDs, keys or client addresses are metric labels.

Persistence operation labels are bounded: `append_command` measures the command SaveChangesAsync call; `find_submit` measures the keyed command lookup and mapping; `find_submit_result` measures the keyed result lookup, deserialization and validation; `save_submit_result` measures serialization, update and affected-row validation. Input validation is outside these scopes. A missing key/result is a successful lookup, while a rejected overwrite is an operation error. These are elapsed client-operation durations, including scheduling/connection/EF work, not SQL Server execution times. Recovery batch reads and pure order-book matching still have no separate stage metric. Measurement does not establish that persistence caused a pause.

See [API load tests](../loadtests/README.md) for a small repeatable snapshot workload to observe in this dashboard.

The **API instance** selector defaults to `matchengine-api` (normal API on 5171). The isolated write-test runner registers a separate `matchengine-write-loadtest` job on 5181 through ignored file discovery, then clears it during cleanup. Select that job and the test time range to view write-test measurements; a completed test no longer has a live scrape target. The generated target file contains only the local API address, no credentials.

Generate snapshot requests to populate runtime panels, then allow at least two 5-second scrapes. Persistence panels require calls through the SQL store; snapshot queries do not produce those measurements. `find_submit_result` appears when the saved-result read path is used (for example, a duplicate keyed request). These dashboards do not create orders automatically. Restart a normally running API to load new instrumentation; an already running process continues using its loaded assemblies.

No traffic can leave percentile panels empty/NaN, and the error ratio undefined. Do not interpret those states as zero latency or proof of no errors. The error ratio includes queue processing errors such as validation/conflicts, not only fatal engine errors. Rejected HTTP requests and pending requests that never reached processing are outside these metrics. Scrape availability does not replace `/health/ready`. Percentiles are bucket estimates; low sample counts are uncertain, and percentiles of separate stages must not be subtracted.

## Networking and persistence

- Prometheus reaches the Windows API through `host.docker.internal:5171`. The API must be reachable through that Docker Desktop host address; validate target status rather than assuming host-loopback access works on every machine. Do not change firewall or bind addresses without checking the target error first.
- Grafana reaches Prometheus through the Compose service name `prometheus:9090`, not `localhost:9090`.
- Published monitoring ports bind only to `127.0.0.1`.
- Named volumes preserve the Prometheus history and Grafana database across container replacement. Prometheus retention is limited to 7 days and 512 MB of retained blocks; these are not hard limits on total disk usage.
- `docker compose stop` stops the containers. `docker compose down` removes containers and the network but preserves named volumes. Adding `-v` deletes the persisted data; it is not a routine stop command.

## Credentials and public repositories

The password is randomly generated in a Git-ignored local file and mounted into Grafana as a Compose secret. The Compose file contains only the file path. This local file is plaintext on disk; Compose secrets do not encrypt it. No SQL credentials are passed to either monitoring service.

Check the ignore rule without printing the password:

```powershell
git check-ignore .secrets/grafana_admin_password
git status --short
```

Do not use `git add -f` for this file. If a real credential is committed, ignoring the file afterwards does not remove it from history; rotate the credential.

Grafana uses the configured admin password when initializing a fresh database. Replacing the secret file later does not reset the password in an existing Grafana volume.

The images use pinned version tags. Review release notes and update deliberately. This setup is a local development environment, not a public monitoring deployment.

## References

- [Docker Compose secrets](https://docs.docker.com/compose/how-tos/use-secrets/)
- [Grafana secret-file configuration](https://grafana.com/docs/grafana/latest/setup-grafana/configure-docker/)
- [Prometheus container installation](https://prometheus.io/docs/prometheus/latest/installation/)
- [Grafana dashboard provisioning](https://grafana.com/docs/grafana/latest/administration/provisioning/)
- [Prometheus histogram quantiles](https://prometheus.io/docs/prometheus/latest/querying/functions/#histogram_quantile)

## Tracing and runtime signals

Tempo runs on host loopback ports 3200 (query API) and 4318 (OTLP/HTTP). It uses a persistent local volume;
no SQL or Grafana credentials are passed to it. Enable API tracing explicitly as described in
[tail-latency diagnostics](../docs/tail-latency-diagnostics.md). The dashboard now includes channel depth,
admission waiters, active orders/levels, pure matching time, checkpoint/recovery, native runtime GC,
allocation, heap and thread-pool data. The Tempo data source is provisioned alongside Prometheus.
