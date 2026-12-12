# Helpers for the opt-in diagnostic mode. Never export SQL text, plans or parameters.

function Assert-IsolatedDatabase([string] $connectionString, [string] $databaseName) {
    $check = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($connectionString)
    if ($databaseName -notmatch '^MatchEngine_Load_[a-f0-9]{32}$' -or
        $check['Initial Catalog'] -cne $databaseName) {
        throw 'Refusing diagnostics outside the generated test database.'
    }
}

function Read-DiagnosticRows([string] $connectionString, [string] $query) {
    $connection = [System.Data.SqlClient.SqlConnection]::new($connectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        try {
            $command.CommandText = $query
            $command.CommandTimeout = 60
            $reader = $command.ExecuteReader()
            try {
                while ($reader.Read()) {
                    $row = [ordered]@{}
                    for ($column = 0; $column -lt $reader.FieldCount; $column++) {
                        $row[$reader.GetName($column)] = if ($reader.IsDBNull($column)) {
                            $null
                        } else { $reader.GetValue($column) }
                    }
                    [pscustomobject]$row
                }
            }
            finally { $reader.Dispose() }
        }
        finally { $command.Dispose() }
    }
    finally { $connection.Dispose() }
}

function Enable-IsolatedQueryStore([string] $connectionString, [string] $databaseName) {
    Assert-IsolatedDatabase $connectionString $databaseName
    Read-DiagnosticRows $connectionString @'
ALTER DATABASE CURRENT SET QUERY_STORE = ON;
ALTER DATABASE CURRENT SET QUERY_STORE (
    OPERATION_MODE = READ_WRITE,
    QUERY_CAPTURE_MODE = ALL,
    WAIT_STATS_CAPTURE_MODE = ON,
    INTERVAL_LENGTH_MINUTES = 1,
    DATA_FLUSH_INTERVAL_SECONDS = 60,
    MAX_STORAGE_SIZE_MB = 32
);
'@ | Out-Null
}

function Export-IsolatedSqlDiagnostics(
    [string] $connectionString, [string] $databaseName, [string] $outputPath) {
    Assert-IsolatedDatabase $connectionString $databaseName
    Read-DiagnosticRows $connectionString 'EXEC sys.sp_query_store_flush_db;' | Out-Null

    $options = @(Read-DiagnosticRows $connectionString @'
SELECT actual_state_desc AS ActualState, query_capture_mode_desc AS CaptureMode,
       wait_stats_capture_mode_desc AS WaitCaptureMode,
       current_storage_size_mb AS StorageMiB
FROM sys.database_query_store_options;
'@)
    $settings = @(Read-DiagnosticRows $connectionString @'
SELECT is_auto_update_stats_on AS AutoUpdateStats,
       is_auto_update_stats_async_on AS AsyncAutoUpdateStats,
       is_auto_shrink_on AS AutoShrink
FROM sys.databases WHERE database_id = DB_ID();
'@)
    $runtime = @(Read-DiagnosticRows $connectionString @'
WITH runtime AS (
    SELECT plan_id, SUM(count_executions) AS Executions,
           SUM(avg_duration * count_executions) / NULLIF(SUM(count_executions), 0) / 1000.0 AS MeanDurationMs,
           MAX(max_duration) / 1000.0 AS MaxDurationMs,
           MAX(max_cpu_time) / 1000.0 AS MaxCpuMs,
           SUM(avg_logical_io_reads * count_executions) / NULLIF(SUM(count_executions), 0) AS MeanLogicalReads
    FROM sys.query_store_runtime_stats
    WHERE execution_type = 0
    GROUP BY plan_id
)
SELECT q.query_id AS QueryId, p.plan_id AS PlanId,
       CASE WHEN t.query_sql_text LIKE '%UPDATE%' AND t.query_sql_text LIKE '%ResultJson%' THEN 'result_update'
            WHEN t.query_sql_text LIKE '%INSERT INTO ~[OrderBookCheckpoints~]%' ESCAPE '~' THEN 'checkpoint_insert'
            WHEN t.query_sql_text LIKE '%INSERT INTO ~[OrderCommands~]%' ESCAPE '~' THEN 'command_insert'
            WHEN t.query_sql_text LIKE '%IdempotencyKey] =%' THEN 'key_lookup'
            ELSE 'other_command_read' END AS Operation,
       r.Executions, r.MeanDurationMs, r.MaxDurationMs, r.MaxCpuMs, r.MeanLogicalReads,
       q.count_compiles AS CompileCount,
       q.avg_compile_duration / 1000.0 AS MeanCompileMs,
       q.last_compile_duration / 1000.0 AS LastCompileMs
FROM sys.query_store_query q
JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id
JOIN sys.query_store_plan p ON p.query_id = q.query_id
JOIN runtime r ON r.plan_id = p.plan_id
WHERE (t.query_sql_text LIKE '%OrderCommands%' OR t.query_sql_text LIKE '%OrderBookCheckpoints%') AND t.query_sql_text NOT LIKE '%query_store%';
'@)
    $waits = @(Read-DiagnosticRows $connectionString @'
SELECT w.plan_id AS PlanId, w.wait_category_desc AS WaitCategory,
       SUM(w.total_query_wait_time_ms) AS TotalWaitMs,
       MAX(w.max_query_wait_time_ms) AS MaxWaitMs
FROM sys.query_store_wait_stats w
JOIN sys.query_store_plan p ON p.plan_id = w.plan_id
JOIN sys.query_store_query q ON q.query_id = p.query_id
JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id
WHERE w.execution_type = 0 AND (t.query_sql_text LIKE '%OrderCommands%' OR t.query_sql_text LIKE '%OrderBookCheckpoints%')
      AND t.query_sql_text NOT LIKE '%query_store%'
GROUP BY w.plan_id, w.wait_category_desc;
'@)
    # Plans can contain sniffed parameter values: parse transiently and export only operator/index names.
    $plans = @(Read-DiagnosticRows $connectionString @'
SELECT p.plan_id AS PlanId, p.query_plan AS PlanXml
FROM sys.query_store_plan p
JOIN sys.query_store_query q ON q.query_id = p.query_id
JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id
WHERE (t.query_sql_text LIKE '%OrderCommands%' OR t.query_sql_text LIKE '%OrderBookCheckpoints%') AND t.query_sql_text NOT LIKE '%query_store%';
'@ | ForEach-Object {
        $xml = [xml]$_.PlanXml
        $namespaces = [System.Xml.XmlNamespaceManager]::new($xml.NameTable)
        $namespaces.AddNamespace('sp', 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')
        [pscustomobject]@{
            PlanId = $_.PlanId
            Operators = @($xml.SelectNodes('//sp:RelOp', $namespaces) |
                ForEach-Object { $_.GetAttribute('PhysicalOp') } | Sort-Object -Unique)
            Indexes = @($xml.SelectNodes('//sp:Object[@Index]', $namespaces) |
                ForEach-Object { $_.GetAttribute('Index') } | Sort-Object -Unique)
        }
    })
    $files = @(Read-DiagnosticRows $connectionString @'
SELECT type_desc AS FileType, size / 128.0 AS SizeMiB,
       growth AS GrowthSetting, is_percent_growth AS IsPercentGrowth
FROM sys.database_files;
'@)

    $growthStatus = 'available'
    $growth = @()
    try {
        $traceOptions = @(Read-DiagnosticRows $connectionString `
            'SELECT COUNT(*) AS TraceCount FROM sys.traces WHERE is_default = 1;')
        if ($traceOptions[0].TraceCount -eq 0) { $growthStatus = 'not_configured' }
        $growth = @(Read-DiagnosticRows $connectionString @'
DECLARE @trace nvarchar(260) = (SELECT TOP(1) path FROM sys.traces WHERE is_default = 1);
IF @trace IS NOT NULL
SELECT CASE EventClass WHEN 92 THEN 'data_growth' ELSE 'log_growth' END AS EventType,
       SWITCHOFFSET(TODATETIMEOFFSET(StartTime, DATEPART(TZOFFSET, SYSDATETIMEOFFSET())), '+00:00') AS StartAtUtc,
       DATEDIFF_BIG(microsecond, StartTime, EndTime) / 1000.0 AS ElapsedMs,
       IntegerData / 128.0 AS GrowthMiB
FROM sys.fn_trace_gettable(@trace, DEFAULT)
WHERE EventClass IN (92, 93) AND DatabaseName = DB_NAME();
'@)
    }
    catch { $growthStatus = 'unavailable' }

    [ordered]@{
        QueryStore = $options
        DatabaseSettings = $settings
        Runtime = $runtime
        Waits = $waits
        Plans = $plans
        DatabaseFiles = $files
        FileGrowthStatus = $growthStatus
        FileGrowthEvents = $growth
        SqlTextOrParametersExported = $false
        Notes = 'Query Store runtime/compile durations are converted from microseconds to milliseconds. Waits are milliseconds. Data is aggregated, not a per-request trace. Query capture and logging affect the workload.'
    } | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $outputPath -Encoding utf8
}

function Export-SafeCommandTimings([string] $logPath, [string] $outputPath) {
    $commands = @(foreach ($line in [System.IO.File]::ReadLines($logPath)) {
        try { $entry = $line | ConvertFrom-Json -ErrorAction Stop } catch { continue }
        if ($entry.Category -ne 'Microsoft.EntityFrameworkCore.Database.Command') { continue }
        if ($entry.Message -notmatch 'Executed DbCommand \((?<elapsed>[\d.,]+)ms\)') { continue }
        # EF's default elapsed message uses N0 formatting (localized group separators, integer ms).
        $duration = [double]([regex]::Replace($Matches.elapsed, '[^\d]', ''))
        $operation = if ($entry.Message -match '(?is)\bUPDATE\b.*?\[ResultJson\]') { 'result_update' }
            elseif ($entry.Message -match '(?is)\bINSERT\s+INTO\s+\[OrderBookCheckpoints\]') { 'checkpoint_insert' }
            elseif ($entry.Message -match '(?is)\bINSERT\s+INTO\s+\[OrderCommands\]') { 'command_insert' }
            elseif ($entry.Message -match '\[IdempotencyKey\] =') { 'key_lookup' }
            else { 'other_command_read' }
        [pscustomobject]@{ Operation = $operation; DurationMs = $duration; Timestamp = $entry.Timestamp }
    })
    $summary = @($commands | Group-Object Operation | ForEach-Object {
        $statistics = $_.Group | Measure-Object -Property DurationMs -Average -Maximum
        [pscustomobject]@{
            Operation = $_.Name
            Count = $_.Count
            MeanMs = $statistics.Average
            MaxMs = $statistics.Maximum
            OverOneSecond = @($_.Group | Where-Object DurationMs -GT 1000).Count
        }
    })
    [ordered]@{
        Commands = $summary
        SlowCommands = @($commands | Where-Object DurationMs -GE 500)
        SqlTextOrParametersExported = $false
        Notes = 'Rounded EF client command elapsed milliseconds, including server/network/scheduling time; not SQL Server execution time. Only successful CommandExecuted events are summarized; no command text or parameters are exported.'
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $outputPath -Encoding utf8
}
