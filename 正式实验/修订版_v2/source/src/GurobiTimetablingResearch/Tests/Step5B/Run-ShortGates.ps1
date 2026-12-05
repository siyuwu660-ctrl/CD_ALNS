param(
    [Parameter(Mandatory=$true)][string]$Package,
    [Parameter(Mandatory=$true)][string]$Output,
    [Parameter(Mandatory=$true)][ValidateSet('Threads','Variants')][string]$Gate,
    [ValidateSet(2,4)][int]$Threads = 2
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Output) { throw 'Use a new gate evidence directory.' }
[IO.Directory]::CreateDirectory($Output) | Out-Null
$solver = Join-Path $Package 'bin/GurobiTimetablingResearch.exe'
$validator = Join-Path $Package 'bin_validation/GurobiTimetablingResearch.ReadOnlyValidation.exe'
$dataset = Join-Path $Package 'data/SMALL_5S_30T_ONEWAY_V3'
$manifest = Get-Content -LiteralPath (Join-Path $Package 'package_manifest.json') -Raw | ConvertFrom-Json
$cases = if ($Gate -eq 'Threads') {
    foreach ($method in @('alns','mip','lbbd','sequential')) { [pscustomobject]@{ Name=$method; Method=$method; Extra=@() } }
} else {
    foreach ($mode in @('shallow','neutral')) { [pscustomobject]@{ Name=$mode; Method='alns'; Extra=@("--repair-mode=$mode") } }
    [pscustomobject]@{ Name='span-cap'; Method='mip'; Extra=@('--span-cap-seconds=12000') }
}
$receipts = foreach ($case in $cases) {
    $attempt = Join-Path $Output $case.Name
    [IO.Directory]::CreateDirectory($attempt) | Out-Null
    [IO.File]::WriteAllText((Join-Path $attempt 'gurobi.env'),"Threads $Threads"+[Environment]::NewLine,[Text.Encoding]::ASCII)
    $run = Join-Path $attempt 'run'
    $log = Join-Path $attempt 'solver.stdout.log'
    $arguments = @('--server-package',"--method=$($case.Method)","--dataset=$dataset","--output=$run",
        '--total=150','--reserve=30','--macro=60','--bound=15','--seed=0','--quota-mode=guided',"--threads=$Threads",
        '--workers=1','--endpoint-occupation-seconds=0') + $case.Extra
    $watch = [Diagnostics.Stopwatch]::StartNew()
    Push-Location $attempt
    try {
        & $solver @arguments *> $log
        $exitCode = $LASTEXITCODE
    } finally { Pop-Location }
    $primary = Get-Content -LiteralPath (Join-Path $run 'server_run_summary.json') -Raw | ConvertFrom-Json
    $detailsPath = if ($case.Method -in @('alns','lbbd')) { 'run_summary.json' } else { 'summary.json' }
    $details = Get-Content -LiteralPath (Join-Path $run $detailsPath) -Raw | ConvertFrom-Json
    foreach ($record in @($primary,$details,(Get-Content -LiteralPath (Join-Path $run 'configuration.json') -Raw | ConvertFrom-Json))) {
        if ($record.runtimeProvenance.gitCommitHash -ne $manifest.gitCommitHash -or $record.runtimeProvenance.threads -ne $Threads) {
            throw "Incorrect provenance or thread budget in $attempt."
        }
    }

    $validationExit = $null
    if ($primary.joint) {
        if ($exitCode -ne 0) { throw "Strict solver result has unexpected exit code in $attempt." }
        $snapshot = Join-Path $run $(if ($case.Method -eq 'alns') { '02_joint_span/joint_feasible.snapshot.json' } else { 'best_joint.snapshot.json' })
        $validationPath = Join-Path $attempt 'independent.json'
        & $validator '--verify-saved-joint' "--dataset=$dataset" "--snapshot=$snapshot" '--endpoint-occupation-seconds=0' '--running-time-supplement-ratio=0.05' *> $validationPath
        $validationExit = $LASTEXITCODE
        $report = Get-Content -LiteralPath $validationPath -Raw | ConvertFrom-Json
        if ($validationExit -ne 0 -or !$report.passed -or $report.findings.Count -ne 0 -or
            $report.snapshotSha256 -ne (Get-FileHash -LiteralPath $snapshot).Hash) { throw "Independent validation failed in $attempt." }
    } elseif ($case.Method -ne 'sequential' -or $exitCode -ne 2 -or $primary.status -notin @('MicroInfeasible','MacroInfeasible')) {
        throw "The Small gate did not reach its expected terminal state in $attempt."
    }

    if ($case.Name -in @('shallow','neutral')) {
        $phase = Get-Content -LiteralPath (Join-Path $run '02_joint_span/configuration.json') -Raw | ConvertFrom-Json
        if ($primary.repairMode -ne $case.Name -or $phase.options.repairMode -ne $case.Name) { throw "Repair-mode propagation failed in $attempt." }
    }
    if ($case.Name -eq 'span-cap') {
        $audit = Get-Content -LiteralPath (Join-Path $run 'sp_strict_audit.json') -Raw | ConvertFrom-Json
        $native = Get-Content -LiteralPath (Join-Path $run 'sp_native_objective.json') -Raw | ConvertFrom-Json
        if (!$audit.withinSpanCap -or !$audit.strictlyVerified -or !$audit.rejectsCapOneSecondBelowActual -or
            $audit.spanCapSeconds -ne 12000 -or $audit.actualSpanSeconds -gt 12000.000001 -or
            $audit.snapshotSha256 -ne $report.snapshotSha256 -or $native.phase -ne 'service_window_penalty' -or
            (Test-Path -LiteralPath (Join-Path $run 'span_bound.json'))) { throw "Capped service audit failed in $attempt." }
    }

    $nativeThreadRecords = @(Get-ChildItem -LiteralPath $run -Recurse -File -Filter '*.log' |
        Select-String -Pattern 'using up to ([0-9]+) threads' | ForEach-Object { [int]$_.Matches[0].Groups[1].Value })
    if (!$nativeThreadRecords.Count -or @($nativeThreadRecords | Where-Object { $_ -gt $Threads }).Count) {
        throw "Native logs do not substantiate the assigned thread limit in $attempt."
    }
    [pscustomobject]@{ gate=$Gate; case=$case.Name; threads=$Threads; nativeMaximum=($nativeThreadRecords | Measure-Object -Maximum).Maximum
        status=$primary.status; exitCode=$exitCode; validationExitCode=$validationExit; solverSeconds=$primary.seconds
        wallSeconds=$watch.Elapsed.TotalSeconds; gitCommitHash=$manifest.gitCommitHash; output=$run }
}
$receipts | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Output 'gates.json') -Encoding utf8
$receipts | Format-Table case,threads,nativeMaximum,status,exitCode,validationExitCode,solverSeconds -AutoSize
