#Requires -Version 7.0

param(
    [ValidateSet('Smoke', 'Compare', 'Overload', 'Snapshot')]
    [string] $Profile = 'Smoke',
    [switch] $SqlDiagnostics,
    [switch] $CaptureTelemetry,
    [ValidateRange(0, 1)]
    [double] $TraceSamplingRatio = 1
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$resultsDirectory = Join-Path $PSScriptRoot 'results'
$apiBuildDirectory = Join-Path $resultsDirectory 'write-api-build'
$targetPath = Join-Path $repositoryRoot 'monitoring/prometheus/test-targets/write-loadtest.json'
$originalConnection = $env:MATCHENGINE_SQL_CONNECTION

if ([string]::IsNullOrWhiteSpace($originalConnection)) {
    throw 'Set MATCHENGINE_SQL_CONNECTION in this terminal. Its value will not be printed.'
}
if (Get-NetTCPConnection -LocalPort 5181 -State Listen -ErrorAction SilentlyContinue) {
    throw 'Port 5181 is in use. This runner will not use or stop an existing API.'
}

$runId = [Guid]::NewGuid().ToString('N')
$databaseName = 'MatchEngine_Load_' + $runId
$builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($originalConnection)
$builder['Initial Catalog'] = $databaseName
$isolatedConnection = $builder.ToString()
$apiProcess = $null
$outputTask = $null
$errorTask = $null
$databaseAttempted = $false
$failure = $null
$cleanupFailure = $null
$verification = $null
$startedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
$overloadQueue = if ($Profile -eq 'Overload') {
    [ordered]@{ Capacity = 1; MaxPendingAdmissions = 2; AdmissionTimeout = '00:00:00.001' }
} else { $null }

function Read-SqlCount([string] $query) {
    $connection = [System.Data.SqlClient.SqlConnection]::new($isolatedConnection)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        try {
            $command.CommandText = $query
            return [long]$command.ExecuteScalar()
        }
        finally { $command.Dispose() }
    }
    finally { $connection.Dispose() }
}

Push-Location $repositoryRoot
try {
    New-Item -ItemType Directory -Force -Path $resultsDirectory | Out-Null
    $env:MATCHENGINE_SQL_CONNECTION = $isolatedConnection

    Write-Output 'Building the API and preparing a new isolated database.'
    & dotnet build MatchEngine.Persistence -c Release --no-restore `
        *> (Join-Path $resultsDirectory 'write-persistence-build.log')
    if ($LASTEXITCODE -ne 0) { throw 'Persistence build failed.' }

    # Separate output avoids overwriting DLLs locked by the normal running API.
    & dotnet build MatchEngine.Api -c Release --no-restore "-p:OutDir=$apiBuildDirectory/" `
        *> (Join-Path $resultsDirectory 'write-build.log')
    if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }

    $databaseAttempted = $true
    & dotnet ef database update --configuration Release --no-build `
        --project MatchEngine.Persistence --startup-project MatchEngine.Persistence `
        *> (Join-Path $resultsDirectory 'write-migrations.log')
    if ($LASTEXITCODE -ne 0) { throw 'Isolated database migration failed.' }

    if ($SqlDiagnostics) {
        . (Join-Path $PSScriptRoot 'SqlDiagnostics.ps1')
        Enable-IsolatedQueryStore $isolatedConnection $databaseName
        Write-Output 'SQL diagnostics enabled only for the generated database.'
    }

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = (Get-Command dotnet).Source
    $startInfo.ArgumentList.Add((Join-Path $apiBuildDirectory 'MatchEngine.Api.dll'))
    $startInfo.WorkingDirectory = Join-Path $repositoryRoot 'MatchEngine.Api'
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.Environment['MATCHENGINE_SQL_CONNECTION'] = $isolatedConnection
    $startInfo.Environment['ASPNETCORE_URLS'] = 'http://localhost:5181'
    $startInfo.Environment['ASPNETCORE_ENVIRONMENT'] = 'LoadTesting'
    $startInfo.Environment['Logging__LogLevel__Default'] = 'Warning'
    $startInfo.Environment['Logging__LogLevel__Microsoft'] = 'Warning'
    if ($null -ne $overloadQueue) {
        foreach ($entry in $overloadQueue.GetEnumerator()) {
            $startInfo.Environment["EngineQueue__$($entry.Key)"] = [string]$entry.Value
        }
    }
    if ($SqlDiagnostics) {
        $startInfo.Environment['Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command'] = 'Information'
        $startInfo.Environment['Logging__Console__FormatterName'] = 'json'
        $startInfo.Environment['Logging__Console__FormatterOptions__TimestampFormat'] = 'O'
        $startInfo.Environment['Logging__Console__FormatterOptions__UseUtcTimestamp'] = 'true'
    }

    if ($CaptureTelemetry) {
        . (Join-Path $PSScriptRoot 'TelemetryDiagnostics.ps1')
        Invoke-RestMethod 'http://localhost:3200/ready' | Out-Null
        Invoke-RestMethod 'http://localhost:9090/-/ready' | Out-Null
        $startInfo.Environment['Tracing__OtlpEndpoint'] = 'http://localhost:4318/v1/traces'
        $startInfo.Environment['Tracing__SamplingRatio'] = $TraceSamplingRatio.ToString([Globalization.CultureInfo]::InvariantCulture)
    }
    $apiProcess = [System.Diagnostics.Process]::new()
    $apiProcess.StartInfo = $startInfo
    if (-not $apiProcess.Start()) { throw 'Could not start the isolated API.' }
    $outputTask = $apiProcess.StandardOutput.ReadToEndAsync()
    $errorTask = $apiProcess.StandardError.ReadToEndAsync()

    $ready = $false
    $startupWatch = [System.Diagnostics.Stopwatch]::StartNew()
    while ($startupWatch.Elapsed.TotalSeconds -lt 30) {
        if ($apiProcess.HasExited) { throw 'The isolated API exited during startup.' }
        try {
            $response = Invoke-WebRequest 'http://localhost:5181/health/ready' -TimeoutSec 1
            if ($response.StatusCode -eq 200) { $ready = $true; break }
        }
        catch { Start-Sleep -Milliseconds 250 }
    }
    if (-not $ready) { throw 'The isolated API did not become ready.' }

    '[{"targets":["host.docker.internal:5181"]}]' |
        Set-Content -LiteralPath $targetPath -Encoding utf8

    $vuCounts = if ($Profile -eq 'Compare') { @(5, 10, 20) } else { @(5) }
    $phasePlan = @($vuCounts | ForEach-Object {
        @{ Script = 'orders-concurrent'; Key = "orders-concurrent-vus$_"; VirtualUsers = $_ }
    }) + @(@{ Script = 'orders-matching'; Key = 'orders-matching'; VirtualUsers = 1 })
    if ($Profile -eq 'Overload') {
        $phasePlan = @(@{ Script = 'orders-overload'; Key = 'orders-overload'; VirtualUsers = 32 })
    }

    if ($Profile -eq 'Snapshot') {
        $phasePlan = @(@{ Script = 'snapshot-smoke'; Key = 'snapshot'; VirtualUsers = 5 })
    }
    if ($CaptureTelemetry) { Start-Sleep -Seconds 10 }
    $reports = @{}
    foreach ($phase in $phasePlan) {
        $phase.StartedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        $scenario = $phase.Script
        Write-Output "Running $($phase.Key) against the isolated API."
        & docker compose -f loadtests/compose.yaml run --rm `
            -e BASE_URL=http://host.docker.internal:5181 `
            -e "CAPTURE_TELEMETRY=$CaptureTelemetry" `
            -e "WRITE_TEST_RUN_ID=$runId" `
            -e "CONCURRENT_VUS=$($phase.VirtualUsers)" `
            -e "OVERLOAD_TEST=$($Profile -eq 'Overload')" `
            k6 run "/scripts/$scenario.js" 2>&1 | Tee-Object -FilePath (Join-Path $resultsDirectory "$($phase.Key)-k6.log")
        if ($LASTEXITCODE -ne 0) { throw "The $scenario scenario failed." }

        $summaryFileName = if ($Profile -eq 'Snapshot') { 'snapshot-summary.json' } else { "$scenario-summary.json" }
        $report = Get-Content -Raw -LiteralPath (Join-Path $resultsDirectory $summaryFileName) |
            ConvertFrom-Json -DateKind String
        if ([DateTimeOffset]$report.generatedAtUtc -lt [DateTimeOffset]$phase.StartedAtUtc) { throw 'The report predates this phase.' }
        if ($Profile -ne 'Snapshot' -and $report.runId -ne $runId) { throw 'The report does not belong to this run.' }
        if ($report.configuration.virtualUsers -ne $phase.VirtualUsers) {
            throw 'The reported user count did not match the phase.'
        }
        $reports[$phase.Key] = $report
        if ($phase.Key -ne $scenario -and $Profile -ne 'Snapshot') {
            Copy-Item -LiteralPath (Join-Path $resultsDirectory $summaryFileName) `
                -Destination (Join-Path $resultsDirectory "$($phase.Key)-summary.json")
        }
    }

    $phaseResults = @($phasePlan | ForEach-Object {
        $phaseReport = $reports[$_.Key]
        [pscustomobject][ordered]@{
            Name = $_.Key
            VirtualUsers = $_.VirtualUsers
            StartedAtUtc = $_.StartedAtUtc
            CompletedAtUtc = $phaseReport.generatedAtUtc
            CompletedCycles = $phaseReport.result.completedCycles
            CommandRequests = $phaseReport.result.commandRequests
            HttpFailureRate = $phaseReport.result.httpFailureRate
        }
    })
    $concurrentCycles = [long](($phaseResults | Where-Object Name -Like 'orders-concurrent-*' |
        Measure-Object -Property CompletedCycles -Sum).Sum)
    $matchingCycles = if ($Profile -in @('Overload', 'Snapshot')) { 0 } else {
        [long]$reports['orders-matching'].result.completedCycles
    }
    if ($Profile -notin @('Overload', 'Snapshot') -and ($concurrentCycles -lt 1 -or $matchingCycles -ne 10)) {
        throw 'The expected workflows did not complete.'
    }

    $book = Invoke-RestMethod 'http://localhost:5181/order-book?limit=10' -TimeoutSec 10
    if (@($book.buyOrders).Count -ne 0 -or @($book.sellOrders).Count -ne 0) {
        throw 'The isolated book is not empty after the workflows.'
    }

    $expectedSubmits = $concurrentCycles + 2 * $matchingCycles
    $expectedCancels = $concurrentCycles + $matchingCycles
    $admissionMetrics = $null
    if ($Profile -eq 'Overload') {
        $overload = $reports['orders-overload'].result
        $expectedSubmits = [long]$overload.acceptedSubmissions
        $expectedCancels = [long]$overload.acceptedCancellations
        if ($expectedSubmits -lt 1 -or $expectedSubmits -ne $expectedCancels -or
            $expectedSubmits -ne $overload.completedCycles -or $overload.unexpected -ne 0) {
            throw 'Overload workflows did not finish cleanly.'
        }
        $metricsText = (Invoke-WebRequest 'http://localhost:5181/metrics' -TimeoutSec 10).Content
        $admissionMetrics = @(foreach ($line in ($metricsText -split "`n")) {
            if ($line -match '^matchengine_requests_admission_rejected_total\{(?<labels>[^}]+)\}\s+(?<count>[0-9]+)\s*$') {
                $labels = $Matches.labels
                $count = [long]$Matches.count
                if ($labels -notmatch 'request_type="(?<type>submit|cancel|snapshot)"') {
                    throw 'Unexpected admission metric request type.'
                }
                $type = $Matches.type
                if ($labels -notmatch 'reason="(?<reason>timeout|waiter_limit)"') {
                    throw 'Unexpected admission metric reason.'
                }
                [pscustomobject]@{ RequestType = $type; Reason = $Matches.reason; Count = $count }
            }
        })
        $submitRejections = [long](($admissionMetrics | Where-Object RequestType -EQ submit |
            Measure-Object Count -Sum).Sum)
        $cancelRejections = [long](($admissionMetrics | Where-Object RequestType -EQ cancel |
            Measure-Object Count -Sum).Sum)
        if ($submitRejections -ne $overload.rejectedSubmissions -or
            $cancelRejections -ne $overload.rejectedCancellations -or $submitRejections -lt 1 -or
            @($admissionMetrics | Where-Object RequestType -EQ snapshot).Count -ne 0) {
            throw 'Admission metrics did not match the observed HTTP rejections.'
        }
        $admissionMetrics | ConvertTo-Json -Depth 4 |
            Set-Content -LiteralPath (Join-Path $resultsDirectory 'overload-admission-metrics.json') -Encoding utf8
    }
    $submitted = Read-SqlCount 'SELECT COUNT_BIG(*) FROM OrderCommands WHERE CommandType = 1'
    $cancelled = Read-SqlCount 'SELECT COUNT_BIG(*) FROM OrderCommands WHERE CommandType = 2'
    $savedResults = Read-SqlCount 'SELECT COUNT_BIG(*) FROM OrderCommands WHERE CommandType = 1 AND ResultJson IS NOT NULL AND IdempotencyKey IS NOT NULL'
    if ($submitted -ne $expectedSubmits -or $cancelled -ne $expectedCancels -or
        $savedResults -ne $expectedSubmits) {
        throw 'Journal or persisted-result counts did not match completed workflows.'
    }

    if ($SqlDiagnostics) {
        Export-IsolatedSqlDiagnostics $isolatedConnection $databaseName `
            (Join-Path $resultsDirectory 'sql-diagnostics.json')
    }

    if ($CaptureTelemetry) {
        Start-Sleep -Seconds 8
        Export-TailTelemetry $phaseResults $resultsDirectory $TraceSamplingRatio
    }
    $verification = [ordered]@{
        RunId = $runId
        StartedAtUtc = $startedAtUtc
        CompletedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
        RepositoryRevision = (git rev-parse HEAD)
        WorkingTreeDirty = [bool](git status --porcelain)
        Profile = $Profile
        SqlDiagnostics = [bool]$SqlDiagnostics
        CaptureTelemetry = [bool]$CaptureTelemetry
        OverloadQueueConfiguration = $overloadQueue
        AdmissionRejections = $admissionMetrics
        Phases = $phaseResults
        ApiPort = 5181
        IsolatedDatabase = $true
        ConcurrentCycles = $concurrentCycles
        MatchingCycles = $matchingCycles
        ExpectedSubmitCommands = $expectedSubmits
        ActualSubmitCommands = $submitted
        ExpectedCancelCommands = $expectedCancels
        ActualCancelCommands = $cancelled
        PersistedSubmitResults = $savedResults
        FinalBookEmpty = $true
        DatabaseRemoved = $false
    }
}
catch {
    $failure = $_.Exception
    $_ | Out-String | Set-Content -LiteralPath (Join-Path $resultsDirectory 'write-failure.log')
    if ($CaptureTelemetry -and $null -ne $apiProcess -and -not $apiProcess.HasExited) {
        try {
            $failedPhases = @($phasePlan | Where-Object { $_.StartedAtUtc } | ForEach-Object {
                @{ Name = $_.Key; StartedAtUtc = $_.StartedAtUtc
                   CompletedAtUtc = if ($reports.ContainsKey($_.Key)) { $reports[$_.Key].generatedAtUtc } else { [DateTimeOffset]::UtcNow.ToString('o') } }
            })
            Export-TailTelemetry $failedPhases $resultsDirectory $TraceSamplingRatio
        } catch { Write-Warning 'Post-failure telemetry capture was incomplete; ignored logs retain the original failure.' }
    }
}
finally {
    try {
        if ($null -ne $apiProcess) {
            if (-not $apiProcess.HasExited) {
                # Only this runner's child process is stopped, after requests finish.
                # This is not a graceful-shutdown test.
                $apiProcess.Kill($true)
                $apiProcess.WaitForExit()
            }
            if ($null -ne $outputTask) {
                $outputTask.GetAwaiter().GetResult() |
                    Set-Content -LiteralPath (Join-Path $resultsDirectory 'write-api.log')
            }
            if ($null -ne $errorTask) {
                $errorTask.GetAwaiter().GetResult() |
                    Set-Content -LiteralPath (Join-Path $resultsDirectory 'write-api-error.log')
            }
            $apiProcess.Dispose()
            if ($SqlDiagnostics -and $null -ne $outputTask) {
                try {
                    Export-SafeCommandTimings (Join-Path $resultsDirectory 'write-api.log') `
                        (Join-Path $resultsDirectory 'ef-command-timings.json')
                }
                catch {
                    # A report-export failure must not skip API/database cleanup.
                    $cleanupFailure = $_.Exception
                    $_ | Out-String | Set-Content -LiteralPath (Join-Path $resultsDirectory 'write-diagnostics-failure.log')
                }
            }
        }

        '[]' | Set-Content -LiteralPath $targetPath -Encoding utf8

        if ($databaseAttempted) {
            $dropBuilder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($env:MATCHENGINE_SQL_CONNECTION)
            if ($databaseName -notmatch '^MatchEngine_Load_[a-f0-9]{32}$' -or
                $dropBuilder['Initial Catalog'] -cne $databaseName) {
                throw 'Refusing database cleanup: the isolated database identity did not match.'
            }
            [System.Data.SqlClient.SqlConnection]::ClearAllPools()
            & dotnet ef database drop --force --configuration Release --no-build `
                --project MatchEngine.Persistence --startup-project MatchEngine.Persistence `
                *> (Join-Path $resultsDirectory 'write-cleanup.log')
            if ($LASTEXITCODE -ne 0) { throw 'Isolated database cleanup failed.' }
            if ($null -ne $verification) { $verification.DatabaseRemoved = $true }
        }
    }
    catch {
        $cleanupFailure = $_.Exception
        $_ | Out-String | Set-Content -LiteralPath (Join-Path $resultsDirectory 'write-cleanup-failure.log')
    }
    finally {
        $env:MATCHENGINE_SQL_CONNECTION = $originalConnection
        Pop-Location
    }
}

if ($null -ne $failure -or $null -ne $cleanupFailure) {
    throw 'The isolated run or its cleanup failed. Review the Git-ignored logs under loadtests/results.'
}

$verification | ConvertTo-Json -Depth 5 |
    Set-Content -LiteralPath (Join-Path $resultsDirectory 'write-verification.json') -Encoding utf8
Write-Output 'All configured scenarios passed; journal counts matched, the book was empty, and the isolated database was removed.'
