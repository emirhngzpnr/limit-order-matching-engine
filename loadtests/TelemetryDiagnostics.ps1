# Captures bounded diagnostic evidence from local collectors. No credentials, SQL text or payloads.
function Export-TailTelemetry($phases, [string] $directory, [double] $samplingRatio = 1) {
    $evidence = @(foreach ($phase in $phases) {
        Write-Host "Capturing telemetry for $($phase.Name)."
        $start = ([DateTimeOffset]$phase.StartedAtUtc).ToUnixTimeSeconds()
        $end = ([DateTimeOffset]$phase.CompletedAtUtc).ToUnixTimeSeconds()
        $selector = '{job="matchengine-write-loadtest",__name__=~"matchengine_.*|dotnet_.*|http_server_request_duration_seconds.*"}'
        $query = [Uri]::EscapeDataString($selector)
        $metrics = Invoke-RestMethod -TimeoutSec 10 "http://localhost:9090/api/v1/query_range?query=$query&start=$start&end=$end&step=5"
        if ($metrics.status -ne 'success') { throw 'Prometheus capture failed.' }
        $searchQuery = [Uri]::EscapeDataString('{ resource.service.name = "MatchEngine.Api" && duration > 100ms }')
        $search = Invoke-RestMethod -TimeoutSec 10 "http://localhost:3200/api/search?q=$searchQuery&start=$start&end=$end&limit=3"
        if ($samplingRatio -gt 0 -and @($search.traces).Count -eq 0) {
            $representativeQuery = [Uri]::EscapeDataString('{ resource.service.name = "MatchEngine.Api" }')
            $search = Invoke-RestMethod -TimeoutSec 10 "http://localhost:3200/api/search?q=$representativeQuery&start=$start&end=$end&limit=2"
        }
        # Capture the slow consumer itself, not only requests queued behind it.
        $stageQuery = [Uri]::EscapeDataString('{ resource.service.name = "MatchEngine.Api" && name =~ "sql.*|checkpoint.create|matching.submit" && duration > 1s }')
        $stageSearch = if ($samplingRatio -gt 0) {
            Invoke-RestMethod -TimeoutSec 10 "http://localhost:3200/api/search?q=$stageQuery&start=$start&end=$end&limit=3"
        } else { $null }
        $responses = @(foreach ($line in (Get-Content -LiteralPath (Join-Path $directory "$($phase.Name)-k6.log"))) {
            if ($line -match 'msg="(?<json>.*)" source=console') {
                try {
                    $json = '"' + $Matches.json + '"' | ConvertFrom-Json
                    $item = ($json | ConvertFrom-Json).telemetryTrace
                    if ($item.traceId -match '^[a-f0-9]{32}$') { $item }
                } catch { }
            }
        })
        $ids = @(@($responses | Sort-Object durationMs -Descending | Select-Object -First 3 -ExpandProperty traceId) +
            @($search.traces | Select-Object -ExpandProperty traceID) +
            @($stageSearch.traces | Select-Object -ExpandProperty traceID) | Sort-Object -Unique)
        if ($samplingRatio -eq 0) { $ids = @() }
        $traces = @(foreach ($id in $ids) {
            if ($id -notmatch '^[a-fA-F0-9]{32}$') { continue }
            try {
                $trace = Invoke-RestMethod -TimeoutSec 10 "http://localhost:3200/api/traces/$id" -Headers @{ Accept = 'application/json' }
                $spans = @(foreach ($batch in @($trace.batches) + @($trace.resourceSpans)) {
                    foreach ($scope in @($batch.scopeSpans) + @($batch.instrumentationLibrarySpans)) {
                        foreach ($span in $scope.spans) {
                            if ($null -eq $span) { continue }
                            $tags = [ordered]@{}
                            foreach ($tag in $span.attributes) {
                                if ($tag.key -in @('request.type','operation','outcome','side','http.route','http.response.status_code','queue.depth','trades.count','recovery.mode','recovery.commands')) {
                                    $tags[$tag.key] = $tag.value
                                }
                            }
                            [pscustomobject]@{ Name = $span.name; SpanId = $span.spanId; ParentSpanId = $span.parentSpanId
                                StartUnixNano = $span.startTimeUnixNano
                                DurationMs = ([double]$span.endTimeUnixNano - [double]$span.startTimeUnixNano) / 1e6
                                Status = $span.status; Tags = $tags }
                        }
                    }
                })
                [pscustomobject]@{ TraceId = $id; Spans = $spans }
            } catch { [pscustomobject]@{ TraceId = $id; CaptureError = "Trace unavailable or collector timeout"; Spans = @() } }
        })
        [pscustomobject]@{ Phase = $phase.Name; StartUnix = $start; EndUnix = $end
            Metrics = $metrics.data.result; SlowResponses = $responses; Traces = $traces }
    })
    [ordered]@{ SamplingRatio = $samplingRatio; ScrapeIntervalSeconds = 5; Phases = $evidence
        Notes = 'Gauge peaks are sampled lower bounds. Histogram quantiles are estimates. Trace and client durations use different boundaries; do not subtract percentiles. Trace IDs are evidence fields, never metric labels.' } |
        ConvertTo-Json -Depth 24 | Set-Content -LiteralPath (Join-Path $directory 'tail-telemetry.json') -Encoding utf8
    (Invoke-WebRequest 'http://localhost:5181/metrics' -TimeoutSec 5).Content |
        Set-Content -LiteralPath (Join-Path $directory 'final-metrics.prom') -Encoding utf8
}
