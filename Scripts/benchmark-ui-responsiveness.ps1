param(
    [string]$ExePath = (Join-Path $PSScriptRoot "..\bin\x64\Release\net11.0-windows10.0.19041.0\DevDesk.exe"),
    [ValidateRange(1, 10)]
    [int]$Runs = 3,
    [ValidateRange(1, 30)]
    [int]$ObserveSeconds = 3
)

$ErrorActionPreference = "Stop"

$resolvedExe = (Resolve-Path $ExePath).Path
if (Get-Process -Name "DevDesk" -ErrorAction SilentlyContinue) {
    throw "DevDesk is already running. Close it before collecting isolated responsiveness samples."
}

$reportRoot = Join-Path $env:TEMP ("DevDesk-UI-Responsiveness-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $reportRoot | Out-Null
$previousDataDirectory = $env:DEVDESK_DATA_DIR
$results = [System.Collections.Generic.List[object]]::new()

try {
    for ($run = 1; $run -le $Runs; $run++) {
        $runData = Join-Path $reportRoot ("run-{0:D2}" -f $run)
        New-Item -ItemType Directory -Path $runData | Out-Null
        $env:DEVDESK_DATA_DIR = $runData

        $process = $null
        try {
            $process = Start-Process -FilePath $resolvedExe -PassThru
            $logDirectory = Join-Path $runData "Logs"
            $deadline = (Get-Date).AddSeconds(30)
            $windowVisible = $false

            while ((Get-Date) -lt $deadline) {
                if ($process.HasExited) {
                    throw "DevDesk exited before its window became visible in run $run."
                }

                if (Test-Path $logDirectory) {
                    $startupLog = Get-ChildItem $logDirectory -Filter "applog-*.log" |
                        Select-String -Pattern "Startup: window hwnd visible" -Quiet
                    if ($startupLog) {
                        $windowVisible = $true
                        break
                    }
                }

                Start-Sleep -Milliseconds 200
            }

            if (-not $windowVisible) {
                throw "DevDesk did not report a visible window within 30 seconds in run $run."
            }

            Start-Sleep -Seconds $ObserveSeconds
        }
        finally {
            if ($null -ne $process -and -not $process.HasExited) {
                if (-not $process.CloseMainWindow()) {
                    Stop-Process -Id $process.Id
                }
                elseif (-not $process.WaitForExit(5000)) {
                    Stop-Process -Id $process.Id
                }
            }
        }

        $logFile = Get-ChildItem (Join-Path $runData "Logs") -Filter "applog-*.log" |
            Sort-Object LastWriteTimeUtc -Descending |
            Select-Object -First 1
        if ($null -eq $logFile) {
            throw "No application log was written in run $run. Raw data: $runData"
        }

        $summary = Select-String -Path $logFile.FullName -Pattern "UI responsiveness summary:" |
            Select-Object -Last 1
        if ($null -eq $summary -or $summary.Line -notmatch (
            "UI responsiveness summary: max operation (?<operation>.+?) took (?<operationMs>-?\d+) ms; " +
            "(?<slow>\d+) slow / (?<over>\d+) over-budget operations; dispatcher heartbeat " +
            "(?<samples>\d+) samples, (?<late>\d+) late, (?<overSamples>\d+) over budget, " +
            "max lateness (?<delayMs>-?\d+) ms"
        )) {
            throw "The app did not write a parseable responsiveness summary in run $run. Raw data: $runData"
        }

        $results.Add([pscustomobject]@{
            Run = $run
            MaxUiOperation = $Matches.operation
            MaxUiOperationMs = [int]$Matches.operationMs
            SlowUiOperations = [int]$Matches.slow
            OverBudgetUiOperations = [int]$Matches.over
            HeartbeatSamples = [int]$Matches.samples
            LateHeartbeatSamples = [int]$Matches.late
            OverBudgetHeartbeatSamples = [int]$Matches.overSamples
            MaxHeartbeatLatenessMs = [int]$Matches.delayMs
            Log = $logFile.FullName
        })
    }
}
finally {
    if ($null -eq $previousDataDirectory) {
        Remove-Item Env:\DEVDESK_DATA_DIR -ErrorAction SilentlyContinue
    }
    else {
        $env:DEVDESK_DATA_DIR = $previousDataDirectory
    }
}

foreach ($result in $results) {
    Write-Output (
        "Run {0}: max UI operation '{1}' {2} ms; {3} over-budget operation(s); heartbeat max lateness {4} ms ({5} over 50 ms). Log: {6}" -f
        $result.Run,
        $result.MaxUiOperation,
        $result.MaxUiOperationMs,
        $result.OverBudgetUiOperations,
        $result.MaxHeartbeatLatenessMs,
        $result.OverBudgetHeartbeatSamples,
        $result.Log
    )
}

$reportPath = Join-Path $reportRoot "summary.json"
$results | ConvertTo-Json -Depth 3 | Set-Content -Path $reportPath -Encoding UTF8
Write-Output "This tool attaches no UI Automation client. Logs and summary: $reportRoot"
