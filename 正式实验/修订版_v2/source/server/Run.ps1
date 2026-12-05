param(
    [ValidateSet('Plan','Status','Preflight','Main','Batch1','Batch2','Ablation','Bounds','Single')][string]$Action = 'Status',
    [ValidateSet('SMALL','JZ','JH')][string]$Case,
    [ValidateSet('alns','mip','lbbd','sequential','structural','strengthened')][string]$Method = 'mip',
    [ValidateSet('guided','control','no-quota','no-retiming','random-train')][string]$Variant = 'guided',
    [ValidateRange(0,2000000000)][int]$Seed = 0,
    [ValidateRange(1,64)][int]$Workers = 1,
    [ValidateRange(1,64)][int]$Threads = 4,
    [ValidateRange(0,86400)][int]$EndpointOccupationSeconds = 0,
    [ValidateRange(0,172800)][int]$TotalSeconds = 0
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts/Server.Common.ps1')
$root = $PSScriptRoot
$config = Read-Json (Join-Path $root 'server_config.json')
$exe = Join-Path $root $config.executable
$validator = Join-Path $root $config.validator
$results = Join-Path $root $config.results
$manifestPath = Join-Path $root 'package_manifest.json'
$packageHash = Get-Sha $manifestPath
$commit = (Read-Json $manifestPath).gitCommitHash

# Create a complete invocation from the case budget and the requested comparison arm.
function New-Job($CaseInfo, [string]$Algorithm, [string]$Arm, [int]$RunSeed, [int]$Occupation) {
    if ($Arm -ne 'guided' -and $Algorithm -ne 'alns') { throw 'Only ALNS has comparison arms.' }
    if ($Algorithm -eq 'alns' -and $Threads -ne 4) { throw 'Packaged ALNS uses four Gurobi threads.' }
    $total = if ($TotalSeconds) { $TotalSeconds } else { [int]$CaseInfo.total }
    if ($total -lt 12) { throw 'A server package job requires at least 12 seconds.' }
    $reserve = [Math]::Min([int]$CaseInfo.reserve, [Math]::Max(2,[int][Math]::Floor($total / 5)))
    $macro = [Math]::Min([int]$CaseInfo.macro, $total - $reserve - 1)
    $bound = [Math]::Min([int]$CaseInfo.bound, $total)
    $id = "$($CaseInfo.id)_$($Algorithm)_$($Arm)_seed$RunSeed"
    if ($Occupation) { $id += "_endpoint$Occupation" }
    if ($TotalSeconds) { $id += "_total$TotalSeconds" }
    if ($Threads -ne 4) { $id += "_threads$Threads" }
    [pscustomobject]@{ id=$id; case=$CaseInfo.id; dataset=$CaseInfo.path; method=$Algorithm; variant=$Arm
        seed=$RunSeed; endpointOccupationSeconds=$Occupation; total=$total; reserve=$reserve; macro=$macro
        bound=$bound; threads=$Threads }
}

function Get-SolverArguments($Job, [string]$Output, [switch]$CheckOnly) {
    $dataPath = Join-Path $root $Job.dataset
    $common = @("--dataset=$dataPath","--endpoint-occupation-seconds=$($Job.endpointOccupationSeconds)","--workers=$Workers")
    if (!$CheckOnly) {
        switch ($Job.method) {
            'structural' { return @('--structural-span-bound', "--certificate-output=$(Join-Path $Output 'certificate.json')") + $common }
            'strengthened' { return @('--strengthened-span-bound',"--bound-output=$Output","--bound-total=$($Job.total)","--bound-threads=$($Job.threads)") + $common }
        }
    }
    $algorithm = if ($Job.method -in @('structural','strengthened')) { 'mip' } else { $Job.method }
    $mode = if ($Job.variant -eq 'control') { 'control' } else { 'guided' }
    $arguments = @('--server-package',"--method=$algorithm","--output=$Output","--total=$($Job.total)",
        "--reserve=$($Job.reserve)","--macro=$($Job.macro)","--bound=$($Job.bound)","--seed=$($Job.seed)",
        "--threads=$($Job.threads)","--quota-mode=$mode") + $common
    switch ($Job.variant) {
        'no-quota' { $arguments += '--disable-quota-expansion' }
        'no-retiming' { $arguments += '--disable-global-retiming' }
        'random-train' { $arguments += '--random-train-neighborhood' }
    }
    if ($CheckOnly) { $arguments += '--check-only' }
    $arguments
}

# Launch without a shell and preserve native stdout, stderr and exit code.
function Start-Child([string]$Executable, [string[]]$Arguments, [string]$Directory, [string]$LogName) {
    $launch = @{ FilePath=$Executable; ArgumentList=(($Arguments | ForEach-Object { Quote-Argument $_ }) -join ' ')
        WorkingDirectory=$Directory; PassThru=$true; WindowStyle='Hidden'
        RedirectStandardOutput=(Join-Path $Directory "$LogName.stdout.log")
        RedirectStandardError=(Join-Path $Directory "$LogName.stderr.log") }
    $child = Start-Process @launch
    $null = $child.Handle
    $child
}

function Complete-Child($Process,[bool]$GuardStopped) {
    try {
        if ($GuardStopped -and !$Process.HasExited) {
            try { $Process.Kill() } catch { if (!$Process.HasExited) { throw } }
        }
        $Process.WaitForExit()
        $Process.Refresh()
        [pscustomobject]@{ exitCode=$Process.ExitCode; guardStopped=$GuardStopped; processId=$Process.Id }
    } finally { $Process.Dispose() }
}

function Invoke-Child([string]$Executable,[string[]]$Arguments,[string]$Directory,[string]$LogName,[int]$Seconds) {
    $process = Start-Child $Executable $Arguments $Directory $LogName
    Complete-Child $process (!$process.WaitForExit($Seconds * 1000))
}

function Write-GurobiEnvironment([string]$Directory,[int]$NativeThreads) {
    [IO.File]::WriteAllText((Join-Path $Directory 'gurobi.env'),"Threads $NativeThreads" + [Environment]::NewLine,[Text.Encoding]::ASCII)
}

function Confirm-Package($Jobs) {
    $null = Assert-Package $root
    if (![Environment]::Is64BitProcess -or $env:OS -ne 'Windows_NT') { throw '64-bit Windows PowerShell is required.' }
    $probe = Join-Path $results ('preflight_' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($probe) | Out-Null
    Write-GurobiEnvironment $probe 4
    $license = Invoke-Child $exe @('--server-package','--license-check') $probe 'license' 45
    $quota = Invoke-Child $exe @('--server-package','--quota-selftest') $probe 'quota' 30
    if ($license.exitCode -ne 0 -or $quota.exitCode -ne 0 -or $license.guardStopped -or $quota.guardStopped) {
        throw "License or quota self-test failed. See $probe."
    }
    $checks = foreach ($job in $Jobs) {
        $work = Join-Path $probe $job.id
        [IO.Directory]::CreateDirectory($work) | Out-Null
        $child = Invoke-Child $exe (Get-SolverArguments $job (Join-Path $work 'unused') -CheckOnly) $work 'check' 45
        if ($child.exitCode -ne 0 -or $child.guardStopped) { throw "Input/CLI validation failed. See $work." }
        $check = Read-Json (Join-Path $work 'check.stdout.log')
        $expected = $config.cases | Where-Object id -eq $job.case
        if ($check.runtimeProvenance.gitCommitHash -ne $commit -or $check.trains -ne $expected.trains -or
            $check.stations -ne $expected.stations -or $check.stationQuotas -ne $expected.stationQuotas -or
            $check.seed -ne $job.seed -or $check.endpointOccupationSeconds -ne $job.endpointOccupationSeconds) {
            throw "Packaged runtime or dataset identity does not match. See $work."
        }
        $check
    }
    $receipt = [pscustomobject]@{ gitCommitHash=$commit; packageManifestSha256=$packageHash
        evidenceDirectory=$probe; license=(Read-Json (Join-Path $probe 'license.stdout.log')); inputs=@($checks) }
    Write-Json (Join-Path $probe 'preflight.json') $receipt
    $receipt
}

function Test-Terminal([string]$Directory,$Job) {
    $file = Join-Path $Directory 'completion.json'
    if (!(Test-Path -LiteralPath $file)) { return $false }
    $receipt = Read-Json $file
    if ($receipt.packageManifestSha256 -ne $packageHash -or $receipt.job.id -ne $Job.id) {
        throw "Completion receipt belongs to another package or job: $file"
    }
    if (!(Test-Path -LiteralPath $receipt.processExitPath) -or !(Test-Path -LiteralPath $receipt.summaryPath) -or
        (Get-Sha $receipt.summaryPath) -ne $receipt.summarySha256 -or
        (Read-Json $receipt.processExitPath).exitCode -ne $receipt.solverExitCode) { return $false }
    if ($receipt.status -eq 'Accepted') {
        if (!(Test-Path -LiteralPath $receipt.snapshotPath) -or !(Test-Path -LiteralPath $receipt.validationPath)) { return $false }
        $audit = Read-Json $receipt.validationPath
        return $audit.passed -eq $true -and $audit.snapshotSha256 -eq (Get-Sha $receipt.snapshotPath) -and
            $audit.runtimeProvenance.gitCommitHash -eq $commit
    }
    $receipt.status -in @('BoundRecorded','ProvenInfeasible','MicroInfeasible','BudgetWithoutAcceptance','NoAcceptedResult')
}

function Start-Attempt($Job) {
    $directory = Join-Path $results $Job.id
    if (Test-Terminal $directory $Job) {
        Write-Host "Skip terminal job $($Job.id)"
        return
    }
    $attempt = Join-Path $directory ('attempt_' + [DateTime]::UtcNow.ToString('yyyyMMdd_HHmmss_fff') + '_' + [guid]::NewGuid().ToString('N').Substring(0,8))
    [IO.Directory]::CreateDirectory($attempt) | Out-Null
    Write-GurobiEnvironment $attempt $Job.threads
    $output = Join-Path $attempt 'solver'
    $arguments = @(Get-SolverArguments $Job $output)
    $started = [DateTimeOffset]::Now
    Write-Json (Join-Path $attempt 'invocation.json') ([pscustomobject]@{ job=$Job; startedAt=$started; executable=$exe
        arguments=$arguments; packageManifestSha256=$packageHash; gitCommitHash=$commit; workerSlots=$Workers })
    $process = Start-Child $exe $arguments $attempt 'solver'
    Write-Host "Running $($Job.id) PID=$($process.Id) ($($Job.total)s)"
    [pscustomobject]@{ job=$Job; directory=$directory; attempt=$attempt; output=$output; process=$process
        started=$started; deadline=$started.AddSeconds($Job.total + $config.wallClockGraceSeconds) }
}

# Independently validate any reported timetable, then persist a restart-safe receipt.
function Complete-Attempt($Run,$Exit) {
    $job = $Run.job
    $summaryName = switch ($job.method) {
        'structural' { 'certificate.json' }
        'mip' { 'summary.json' }
        'strengthened' { 'summary.json' }
        'sequential' { 'summary.json' }
        default { 'run_summary.json' }
    }
    $summaryPath = Join-Path $Run.output $summaryName
    $snapshotPath = Join-Path $Run.output $(if ($job.method -eq 'alns') { '02_joint_span/joint_feasible.snapshot.json' } else { 'best_joint.snapshot.json' })
    $exitPath = Join-Path $Run.attempt 'process_exit.json'
    Write-Json $exitPath $Exit
    $summary = if (Test-Path -LiteralPath $summaryPath) { Read-Json $summaryPath } else { $null }
    $validationPath = $null
    $validationExitCode = $null
    $boundJob = $job.method -in @('structural','strengthened')
    $joint = if ($job.method -eq 'alns') { $summary.joint.jointFeasible } else { $summary.jointFeasible }
    $status = 'Failed'
    if ($Exit.guardStopped) { $status = 'WallClockGuard' }
    elseif ($summary -and $summary.runtimeProvenance.gitCommitHash -eq $commit -and $Exit.exitCode -in @(0,2) -and
        $summary.status -notmatch '^Error|UnknownError|FinalVerificationError') {
        if ($boundJob -and $Exit.exitCode -eq 0 -and $null -ne $summary.lowerBoundSeconds) { $status = 'BoundRecorded' }
        elseif ($joint -and $Exit.exitCode -eq 0 -and (Test-Path -LiteralPath $snapshotPath)) {
            $dataPath = Join-Path $root $job.dataset
            $arguments = @('--verify-saved-joint',"--dataset=$dataPath","--snapshot=$snapshotPath",
                "--endpoint-occupation-seconds=$($job.endpointOccupationSeconds)",'--running-time-supplement-ratio=0.05')
            $auditProcess = Invoke-Child $validator $arguments $Run.attempt 'validation' ([int]$config.validationSeconds)
            $validationPath = Join-Path $Run.attempt 'validation.stdout.log'
            $validationExitCode = $auditProcess.exitCode
            $audit = if (!$auditProcess.guardStopped -and $validationExitCode -eq 0) { Read-Json $validationPath } else { $null }
            $status = if ($audit.passed -eq $true -and $audit.findings.Count -eq 0 -and
                $audit.snapshotSha256 -eq (Get-Sha $snapshotPath) -and $audit.runtimeProvenance.gitCommitHash -eq $commit) {
                'Accepted'
            } else { 'IndependentValidationFailed' }
        } elseif (!$joint -and !(Test-Path -LiteralPath $snapshotPath) -and $Exit.exitCode -eq 2) {
            $status = switch -Regex ($summary.status) {
                '^MicroInfeasible$' { 'MicroInfeasible'; break }
                '^(MacroInfeasible|Infeasible|ProvenInfeasible)' { 'ProvenInfeasible'; break }
                'Budget|TimeLimit' { 'BudgetWithoutAcceptance'; break }
                default { 'NoAcceptedResult' }
            }
        }
    }
    $receipt = [pscustomobject]@{ job=$job; gitCommitHash=$commit; packageManifestSha256=$packageHash
        status=$status; solverStatus=$summary.status; solverExitCode=$Exit.exitCode; validationExitCode=$validationExitCode
        started=$Run.started; finished=[DateTimeOffset]::Now; processExitPath=$exitPath
        summaryPath=$summaryPath; summarySha256=$(if ($summary) { Get-Sha $summaryPath })
        snapshotPath=$(if ($joint) { $snapshotPath }); validationPath=$validationPath }
    Write-Json (Join-Path $Run.attempt 'completion.json') $receipt
    Write-Json (Join-Path $Run.directory 'completion.json') $receipt
    Write-Host "$($job.id) $status (solver exit $($Exit.exitCode))"
    $status -in @('Accepted','BoundRecorded','ProvenInfeasible','MicroInfeasible','BudgetWithoutAcceptance','NoAcceptedResult')
}

function Get-Plan([string]$PlanAction) {
    $cases = @($config.cases | Where-Object { !$Case -or $_.id -eq $Case })
    switch ($PlanAction) {
        {$_ -in @('Batch2','Ablation')} {
            $large = $config.cases | Where-Object id -eq 'JH'
            if ($Case -and $Case -ne 'JH') { throw 'Batch 2 six-seed ablations use JH.' }
            foreach ($runSeed in $config.ablationSeeds) {
                foreach ($arm in @('guided','no-quota','no-retiming','random-train')) { New-Job $large 'alns' $arm $runSeed 0 }
            }
            $medium = $config.cases | Where-Object id -eq 'JZ'
            foreach ($duration in $config.jzEndpointSensitivitySeconds) { New-Job $medium 'alns' 'guided' 0 $duration }
        }
        'Single' {
            if (!$Case) { throw 'Single requires -Case.' }
            New-Job $cases[0] $Method $Variant $Seed $EndpointOccupationSeconds
        }
        'Bounds' {
            foreach ($caseInfo in $cases) {
                foreach ($algorithm in @('structural','strengthened','mip')) { New-Job $caseInfo $algorithm 'guided' $Seed $EndpointOccupationSeconds }
            }
        }
        default {
            $algorithms = @('alns','mip','lbbd')
            if ($PlanAction -ne 'Main') { $algorithms += 'sequential' }
            foreach ($caseInfo in $cases) {
                foreach ($algorithm in $algorithms) { New-Job $caseInfo $algorithm 'guided' 0 0 }
            }
        }
    }
}

if ($Action -eq 'Status') {
    if (Test-Path -LiteralPath $results) {
        Get-ChildItem -LiteralPath $results -Directory | ForEach-Object {
            $path = Join-Path $_.FullName 'completion.json'
            if (Test-Path -LiteralPath $path) { Read-Json $path }
        } | Select-Object @{Name='Job';Expression={$_.job.id}},status,solverStatus,solverExitCode,validationExitCode | Format-Table -AutoSize
    }
    exit 0
}
$jobs = @(Get-Plan $Action)
if ($Action -eq 'Plan') {
    if (!$Case) { $jobs += @(Get-Plan 'Batch2') }
    ConvertTo-Json -InputObject $jobs -Depth 10
    exit 0
}

[IO.Directory]::CreateDirectory($results) | Out-Null
$lock = [IO.File]::Open((Join-Path $results 'queue.lock'),'OpenOrCreate','ReadWrite','None')
$active = @()
$failed = $false
try {
    # A detached native solver from a stopped launcher still owns its attempt directory.
    $prefix = [IO.Path]::GetFullPath($results).TrimEnd('\') + '\'
    $live = Get-CimInstance Win32_Process -Filter "Name = 'GurobiTimetablingResearch.exe'" | Where-Object {
        $_.ExecutablePath -eq $exe -and $_.CommandLine -and
        $_.CommandLine.IndexOf($prefix,[StringComparison]::OrdinalIgnoreCase) -ge 0
    }
    if ($live) { throw "A prior native solver still owns $results." }
    $preflight = Confirm-Package $jobs
    if ($Action -eq 'Preflight') { $preflight | ConvertTo-Json -Depth 12; exit 0 }
    $next = 0
    while ($next -lt $jobs.Count -or $active.Count) {
        while ($next -lt $jobs.Count -and $active.Count -lt $Workers) {
            $launched = Start-Attempt $jobs[$next++]
            if ($launched) { $active += $launched }
        }
        foreach ($run in @($active)) {
            $finished = $run.process.HasExited
            $expired = [DateTimeOffset]::Now -ge $run.deadline
            if (!$finished -and !$expired) { continue }
            $exit = Complete-Child $run.process (!$finished -and $expired)
            $active = @($active | Where-Object { $_ -ne $run })
            if (!(Complete-Attempt $run $exit)) { $failed = $true }
        }
        if ($active.Count) { Start-Sleep -Milliseconds 200 }
    }
} finally {
    foreach ($run in $active) { $run.process.Dispose() }
    $lock.Dispose()
}
if ($failed) { exit 1 }
exit 0
