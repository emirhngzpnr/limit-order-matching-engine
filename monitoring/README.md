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

Grafana: <http://localhost:3000>. Username: `admin`. Read the password locally from `.secrets/grafana_admin_password`; do not paste it into chats, screenshots or tracked files. The Prometheus data source is provisioned automatically. Dashboard creation is a later step.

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
