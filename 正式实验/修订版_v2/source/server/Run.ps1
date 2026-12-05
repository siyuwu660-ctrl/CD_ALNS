param(
    [ValidateSet('Preflight','Plan','Status','Batch1','Waves','Sensitivity','Batch2','Bounds','Single','All','Main','Ablation')]
    [string]$Action = 'Status',
    [ValidateSet('All','Batch1','Waves','Sensitivity','Batch2','Bounds','Single','Main','Ablation')]
    [string]$Queue = 'All',
    [string]$Case,
    [ValidateSet('alns','mip','lbbd','sequential','structural','strengthened')][string]$Method = 'mip',
    [ValidateSet('guided','control','no-quota','no-retiming','random-train')][string]$Variant = 'guided',
    [ValidateSet('full','shallow','neutral')][string]$RepairMode,
    [double]$SpanCapSeconds,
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

# Return a fully specified job, with IDs tied to the dataset and effective run options.
# An explicitly labeled repair arm has a separate ID from the default guided baseline.
function New-Job {
    param($CaseInfo, [string]$Algorithm, [string]$Arm, [int]$RunSeed, [int]$Occupation,
        [string]$Batch, [int]$DefaultTotal = 0, [int]$DefaultMacro = 0,
        [string]$JobRepairMode, [double]$CapSeconds = 0)

    if (($Arm -ne 'guided' -or $JobRepairMode) -and $Algorithm -ne 'alns') {
        throw 'Only ALNS accepts comparison arms or repair modes.'
    }
    if ($JobRepairMode -and $Arm -ne 'guided') {
        throw 'Repair mode cannot be combined with quota control or a component ablation.'
    }
    if ($CapSeconds -gt 0 -and $Algorithm -ne 'mip') { throw 'Span caps require the mip method.' }
    $total = if ($TotalSeconds) { $TotalSeconds } elseif ($DefaultTotal) { $DefaultTotal } else { [int]$CaseInfo.total }
    if ($total -lt 12) { throw 'A server package job requires at least 12 seconds.' }
    $reserve = [Math]::Min([int]$CaseInfo.reserve, [Math]::Max(2,[int][Math]::Floor($total / 5)))
    $preferredMacro = if ($DefaultMacro) { $DefaultMacro } else { [int]$CaseInfo.macro }
    $macro = [Math]::Min($preferredMacro, [int][Math]::Floor($total * 0.6))
    $bound = [Math]::Min([int]$CaseInfo.bound, $total)
    $label = if ($JobRepairMode) { $JobRepairMode } else { $Arm }
    $id = "$($CaseInfo.id)_$($Algorithm)_$($label)_seed$RunSeed"
    if ($Occupation) { $id += "_endpoint$Occupation" }
    if ($total -ne $CaseInfo.total) { $id += "_total$total" }
    if ($DefaultMacro -and $macro -ne [Math]::Min([int]$CaseInfo.macro, [int][Math]::Floor($total * 0.6))) {
        $id += "_macro$macro"
    }
    if ($CapSeconds -gt 0) { $id += '_cap' + $CapSeconds.ToString('R',[Globalization.CultureInfo]::InvariantCulture) }
    if ($Threads -ne 4) { $id += "_threads$Threads" }
    [pscustomobject]@{
        id=$id; batch=$Batch; case=$CaseInfo.id; corridor=$CaseInfo.corridor; dataset=$CaseInfo.path
        method=$Algorithm; variant=$label; quotaMode=$(if ($Arm -eq 'control') { 'control' } else { 'guided' })
        repairMode=$(if ($JobRepairMode) { $JobRepairMode } else { $null })
        spanCapSeconds=$(if ($CapSeconds -gt 0) { $CapSeconds } else { $null }); seed=$RunSeed
        endpointOccupationSeconds=$Occupation; total=$total; reserve=$reserve; macro=$macro
        bound=$bound; threads=$Threads; exclusive=($CaseInfo.id -eq 'JH' -and $Algorithm -eq 'mip')
    }
}

# Return deterministic job order for one queue, with corridor or exact-dataset filtering.
# All preserves phase boundaries so Workers can only overlap jobs from one phase.
function Get-Plan([string]$PlanAction) {
    switch ($PlanAction) {
        'All' {
            foreach ($stage in @('Batch1','Waves','Sensitivity','Batch2')) { Get-Plan $stage }
        }
        'Waves' {
            foreach ($caseInfo in $config.cases | Where-Object sourceArchive -eq 'waves') {
                foreach ($algorithm in @('alns','mip')) { New-Job $caseInfo $algorithm 'guided' 0 0 'Waves' }
            }
        }
        'Sensitivity' {
            $medium = $config.cases | Where-Object id -eq 'JZ'
            $limits = $config.sensitivity
            foreach ($caseInfo in $config.cases | Where-Object { $_.id -eq 'JZ' -or $_.sourceArchive -eq 'quota' }) {
                New-Job $caseInfo 'alns' 'guided' 0 0 'Sensitivity' $limits.total $limits.macro
            }
            foreach ($cap in $limits.jzSpanCapsSeconds) {
                New-Job $medium 'mip' 'guided' 0 0 'Sensitivity' $limits.total $limits.macro -CapSeconds $cap
            }
        }
        { $_ -in @('Batch2','Ablation') } {
            $large = $config.cases | Where-Object id -eq 'JH'
            $medium = $config.cases | Where-Object id -eq 'JZ'
            $ablation = $config.ablation
            foreach ($runSeed in $ablation.seeds) {
                foreach ($mode in $ablation.jhRepairModes) {
                    New-Job $large 'alns' 'guided' $runSeed 0 'Batch2' -JobRepairMode $mode
                }
                foreach ($arm in $ablation.jzVariants) {
                    New-Job $medium 'alns' $arm $runSeed 0 'Batch2' $ablation.jzTotal $ablation.jzMacro
                }
            }
            foreach ($duration in $ablation.jzEndpointSeconds) {
                New-Job $medium 'alns' 'guided' 0 $duration 'Batch2' $ablation.jzTotal $ablation.jzMacro
            }
        }
        'Single' {
            if (!$Case) { throw 'Single requires -Case.' }
            $caseInfo = $config.cases | Where-Object id -eq $Case
            New-Job $caseInfo $Method $Variant $Seed $EndpointOccupationSeconds 'Single' -JobRepairMode $RepairMode -CapSeconds $SpanCapSeconds
        }
        'Bounds' {
            foreach ($caseInfo in $config.cases | Where-Object { ($Case -and $_.id -eq $Case) -or (!$Case -and $_.sourceArchive -eq 'standard') }) {
                foreach ($algorithm in @('structural','strengthened','mip')) {
                    New-Job $caseInfo $algorithm 'guided' $Seed $EndpointOccupationSeconds 'Bounds'
                }
            }
        }
        default {
            $algorithms = @('alns','mip','lbbd')
            if ($PlanAction -ne 'Main') { $algorithms += 'sequential' }
            foreach ($caseInfo in $config.cases | Where-Object sourceArchive -eq 'standard') {
                foreach ($algorithm in $algorithms) { New-Job $caseInfo $algorithm 'guided' 0 0 $PlanAction }
            }
        }
    }
}

# Return native arguments for the selected runner or a read-only static input check.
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
    $arguments = @('--server-package',"--method=$algorithm","--output=$Output","--total=$($Job.total)",
        "--reserve=$($Job.reserve)","--macro=$($Job.macro)","--bound=$($Job.bound)","--seed=$($Job.seed)",
        "--threads=$($Job.threads)","--quota-mode=$($Job.quotaMode)") + $common
    switch ($Job.variant) {
        'no-quota' { $arguments += '--disable-quota-expansion' }
        'no-retiming' { $arguments += '--disable-global-retiming' }
        'random-train' { $arguments += '--random-train-neighborhood' }
    }
    if ($Job.repairMode) { $arguments += "--repair-mode=$($Job.repairMode)" }
    if ($null -ne $Job.spanCapSeconds) {
        $arguments += '--span-cap-seconds=' + $Job.spanCapSeconds.ToString('R',[Globalization.CultureInfo]::InvariantCulture)
    }
    if ($CheckOnly) { $arguments += '--check-only' }
    $arguments
}

# Start a native process with a dedicated working directory and independently redirected logs.
function Start-Child([string]$Executable, [string[]]$Arguments, [string]$Directory, [string]$LogName) {
    $launch = @{ FilePath=$Executable; ArgumentList=(($Arguments | ForEach-Object { Quote-Argument $_ }) -join ' ')
        WorkingDirectory=$Directory; PassThru=$true; WindowStyle='Hidden'
        RedirectStandardOutput=(Join-Path $Directory "$LogName.stdout.log")
        RedirectStandardError=(Join-Path $Directory "$LogName.stderr.log") }
    $child = Start-Process @launch
    $null = $child.Handle
    $child
}

# Reap one child and preserve its native exit code, including after a wall-clock stop.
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

# Run one probe or independent verifier within its own time budget.
function Invoke-Child([string]$Executable,[string[]]$Arguments,[string]$Directory,[string]$LogName,[int]$Seconds) {
    $process = Start-Child $Executable $Arguments $Directory $LogName
    Complete-Child $process (!$process.WaitForExit($Seconds * 1000))
}

# Supply the native thread default for models created by this job.
function Write-GurobiEnvironment([string]$Directory,[int]$NativeThreads) {
    [IO.File]::WriteAllText((Join-Path $Directory 'gurobi.env'),"Threads $NativeThreads" + [Environment]::NewLine,[Text.Encoding]::ASCII)
}

# Verify package identity, concurrent licensing and every job's CLI and normalized input.
function Confirm-Package($Jobs) {
    $manifest = Assert-Package $root
    if ($manifest.tag -ne 'v2.1-frozen' -or @($manifest.datasets.PSObject.Properties).Count -ne 17) {
        throw 'The package manifest does not identify the 17 frozen data sets.'
    }
    if (![Environment]::Is64BitProcess -or $env:OS -ne 'Windows_NT' -or $PSVersionTable.PSVersion.Major -lt 4) {
        throw '64-bit Windows PowerShell 4.0 or newer is required.'
    }
    $probe = Join-Path $results ('preflight_' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($probe) | Out-Null
    Write-GurobiEnvironment $probe 1
    $licenseProcess = Invoke-Child $exe @('--server-package','--license-check',"--threads=$Threads") $probe 'license' 90
    $quota = Invoke-Child $exe @('--server-package','--quota-selftest') $probe 'quota' 30
    if ($licenseProcess.exitCode -ne 0 -or $quota.exitCode -ne 0 -or $licenseProcess.guardStopped -or $quota.guardStopped) {
        throw "License or quota self-test failed. See $probe."
    }
    $license = Read-Json (Join-Path $probe 'license.stdout.log')
    if ($license.passed -ne $true -or $license.threads -ne $Threads -or $license.concurrentEnvironments -ne $Threads -or
        $license.runtimeProvenance.gitCommitHash -ne $commit -or $license.availablePhysicalMemoryBytes -le 0 -or
        $license.logicalProcessors -le 0) {
        throw "Concurrent license or machine identity does not match. See $probe."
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
            $check.seed -ne $job.seed -or $check.endpointOccupationSeconds -ne $job.endpointOccupationSeconds -or
            $check.threads -ne $job.threads -or $check.runtimeProvenance.threads -ne $job.threads) {
            throw "Packaged runtime or dataset identity does not match. See $work."
        }
        [pscustomobject]@{ jobId=$job.id; dataset=$job.dataset; result=$check }
    }
    $receipt = [pscustomobject]@{
        gitCommitHash=$commit; packageManifestSha256=$packageHash
        evidenceDirectory=$probe; license=$license; checkedDatasets=@($Jobs.dataset | Sort-Object -Unique); inputs=@($checks)
    }
    Write-Json (Join-Path $probe 'preflight.json') $receipt
    $receipt
}

# Check the verifier's prior result against the snapshot and the frozen revision.
function Test-Validation($SnapshotValidation) {
    if ($SnapshotValidation.exitCode -ne 0 -or $SnapshotValidation.guardStopped -or
        !(Test-Path -LiteralPath $SnapshotValidation.snapshotPath) -or !(Test-Path -LiteralPath $SnapshotValidation.validationPath)) {
        return $false
    }
    $audit = Read-Json $SnapshotValidation.validationPath
    return $audit.passed -eq $true -and @($audit.findings).Count -eq 0 -and
        $audit.snapshotSha256 -eq (Get-Sha $SnapshotValidation.snapshotPath) -and
        $audit.runtimeProvenance.gitCommitHash -eq $commit
}

# Verify the capped scalar run used its strict saved-snapshot readback as its result.
function Test-SpanAudit($Job,[string]$Snapshot,[string]$AuditPath) {
    if ($null -eq $Job.spanCapSeconds) { return $true }
    if (!(Test-Path -LiteralPath $AuditPath) -or !(Test-Path -LiteralPath $Snapshot)) { return $false }
    $audit = Read-Json $AuditPath
    return $audit.strictlyVerified -eq $true -and $audit.withinSpanCap -eq $true -and
        $audit.spanCapSeconds -eq $Job.spanCapSeconds -and $null -ne $audit.actualSpanSeconds -and
        [double]$audit.actualSpanSeconds -le ($Job.spanCapSeconds + 0.000001) -and
        $audit.snapshotSha256 -eq (Get-Sha $Snapshot)
}

# Skip a past job only if its process, summary and every required snapshot audit still match.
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
        if (@($receipt.snapshotValidations | Where-Object snapshotPath -eq $receipt.snapshotPath).Count -ne 1) { return $false }
        foreach ($audit in $receipt.snapshotValidations) {
            if (!(Test-Validation $audit)) { return $false }
        }
        return Test-SpanAudit $Job $receipt.snapshotPath $receipt.spanAuditPath
    }
    $receipt.status -in @('BoundRecorded','ProvenInfeasible','MicroInfeasible','BudgetWithoutAcceptance','NoAcceptedResult')
}

# Launch one new attempt without changing any earlier evidence. Return nothing for a terminal job.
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
    $started = [DateTimeOffset]::UtcNow
    Write-Json (Join-Path $attempt 'invocation.json') ([pscustomobject]@{ job=$Job; startedAt=$started; executable=$exe
        arguments=$arguments; packageManifestSha256=$packageHash; gitCommitHash=$commit; workerSlots=$Workers })
    $process = Start-Child $exe $arguments $attempt 'solver'
    Write-Host "Running $($Job.id) PID=$($process.Id) ($($Job.total)s)"
    [pscustomobject]@{ job=$Job; directory=$directory; attempt=$attempt; output=$output; process=$process
        started=$started; deadline=$started.AddSeconds($Job.total + $config.wallClockGraceSeconds) }
}

# Run the independent validator for a published solution and retain its process evidence.
function Invoke-Validation($Job,[string]$Attempt,[string]$Snapshot,[string]$LogName) {
    $dataPath = Join-Path $root $Job.dataset
    $arguments = @('--verify-saved-joint',"--dataset=$dataPath","--snapshot=$Snapshot",
        "--endpoint-occupation-seconds=$($Job.endpointOccupationSeconds)",'--running-time-supplement-ratio=0.05')
    $child = Invoke-Child $validator $arguments $Attempt $LogName ([int]$config.validationSeconds)
    [pscustomobject]@{ snapshotPath=$Snapshot; validationPath=(Join-Path $Attempt "$LogName.stdout.log")
        exitCode=$child.exitCode; guardStopped=$child.guardStopped; processId=$child.processId }
}

# Audit every reported final or first-accepted solution, even if the native solver later fails.
# Return true only for a restart-safe terminal receipt. Keep abnormal exits separate from validation.
function Complete-Attempt($Run,$Exit) {
    $job = $Run.job
    $summaryName = switch ($job.method) {
        'structural' { 'certificate.json' }
        'alns' { 'run_summary.json' }
        'lbbd' { 'run_summary.json' }
        default { 'summary.json' }
    }
    $summaryPath = Join-Path $Run.output $summaryName
    $snapshotPath = Join-Path $Run.output $(if ($job.method -eq 'alns') { '02_joint_span/joint_feasible.snapshot.json' } else { 'best_joint.snapshot.json' })
    $firstPath = Join-Path $Run.output '02_joint_span/first_joint_feasible.snapshot.json'
    $spanAuditPath = Join-Path $Run.output 'sp_strict_audit.json'
    $exitPath = Join-Path $Run.attempt 'process_exit.json'
    Write-Json $exitPath $Exit
    $summary = if (Test-Path -LiteralPath $summaryPath) { Read-Json $summaryPath } else { $null }
    $finalAudit = $null
    $validations = @(
        if (Test-Path -LiteralPath $snapshotPath) {
            $finalAudit = Invoke-Validation $job $Run.attempt $snapshotPath 'validation'
            $finalAudit
        }
        if ($job.method -eq 'alns' -and (Test-Path -LiteralPath $firstPath)) {
            Invoke-Validation $job $Run.attempt $firstPath 'first_validation'
        }
    )
    $allAuditsPassed = $null -ne $finalAudit
    foreach ($audit in $validations) {
        if (!(Test-Validation $audit)) { $allAuditsPassed = $false }
    }
    $boundJob = $job.method -in @('structural','strengthened')
    $joint = if ($job.method -eq 'alns') { $summary.joint.jointFeasible } else { $summary.jointFeasible }
    $status = 'Failed'
    if ($Exit.guardStopped) { $status = 'WallClockGuard' }
    elseif ($summary -and $summary.runtimeProvenance.gitCommitHash -eq $commit -and $Exit.exitCode -in @(0,2) -and
        $summary.status -notmatch '^Error|UnknownError|FinalVerificationError') {
        if ($boundJob -and $Exit.exitCode -eq 0 -and $null -ne $summary.lowerBoundSeconds) { $status = 'BoundRecorded' }
        elseif ($joint -and $Exit.exitCode -eq 0) {
            if ($allAuditsPassed -and (Test-SpanAudit $job $snapshotPath $spanAuditPath)) { $status = 'Accepted' }
            else { $status = 'IndependentValidationFailed' }
        } elseif (!$joint -and !$validations.Count -and $Exit.exitCode -eq 2) {
            $status = switch -Regex ($summary.status) {
                '^MicroInfeasible$' { 'MicroInfeasible'; break }
                '^(MacroInfeasible|Infeasible|ProvenInfeasible)$' { 'ProvenInfeasible'; break }
                'Budget|TimeLimit' { 'BudgetWithoutAcceptance'; break }
                default { 'NoAcceptedResult' }
            }
        }
    }
    $receipt = [pscustomobject]@{ job=$job; gitCommitHash=$commit; packageManifestSha256=$packageHash
        status=$status; solverStatus=$summary.status; solverExitCode=$Exit.exitCode; validationExitCode=$finalAudit.exitCode
        started=$Run.started; finished=[DateTimeOffset]::UtcNow; processExitPath=$exitPath
        summaryPath=$summaryPath; summarySha256=$(if ($summary) { Get-Sha $summaryPath })
        snapshotPath=$finalAudit.snapshotPath; validationPath=$finalAudit.validationPath; snapshotValidations=$validations
        spanAuditPath=$(if ($null -ne $job.spanCapSeconds) { $spanAuditPath }) }
    Write-Json (Join-Path $Run.attempt 'completion.json') $receipt
    Write-Json (Join-Path $Run.directory 'completion.json') $receipt
    Write-Host "$($job.id) $status (solver exit $($Exit.exitCode))"
    $status -in @('Accepted','BoundRecorded','ProvenInfeasible','MicroInfeasible','BudgetWithoutAcceptance','NoAcceptedResult')
}

# Run one batch using real process slots. An exclusive job must drain the queue and hold every slot until it exits.
# Return false if any attempt fails its terminal checks. Release handles after unexpected launcher failures.
function Invoke-Queue($Jobs) {
    $active = @()
    $next = 0
    $failed = $false
    try {
        while ($next -lt $Jobs.Count -or $active.Count) {
            while ($next -lt $Jobs.Count -and $active.Count -lt $Workers) {
                $job = $Jobs[$next]
                if ($active.Count -and ($job.exclusive -or $active[0].job.exclusive)) { break }
                $launched = Start-Attempt $job
                $next++
                if ($launched) { $active += $launched }
                if ($launched -and $job.exclusive) { break }
            }
            foreach ($run in @($active)) {
                $finished = $run.process.HasExited
                $expired = [DateTimeOffset]::UtcNow -ge $run.deadline
                if (!$finished -and !$expired) { continue }
                $exit = Complete-Child $run.process (!$finished -and $expired)
                $active = @($active | Where-Object { $_ -ne $run })
                if (!(Complete-Attempt $run $exit)) { $failed = $true }
            }
            if ($active.Count) { Start-Sleep -Milliseconds 200 }
        }
    } finally {
        foreach ($run in $active) { $run.process.Dispose() }
    }
    return !$failed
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
$selectedQueue = if ($Action -in @('Plan','Preflight')) { $Queue } else { $Action }
if ($Case -and !($config.cases | Where-Object id -eq $Case)) { throw "Unknown case: $Case" }
if ($PSBoundParameters.ContainsKey('SpanCapSeconds') -and
    ([double]::IsNaN($SpanCapSeconds) -or [double]::IsInfinity($SpanCapSeconds) -or $SpanCapSeconds -le 0)) {
    throw 'Specify a finite positive span cap.'
}
if (($RepairMode -or $SpanCapSeconds) -and $selectedQueue -ne 'Single') {
    throw 'Specify a repair mode or span cap only for Single.'
}
$jobs = @(Get-Plan $selectedQueue | Where-Object { !$Case -or $_.case -eq $Case -or
    ($selectedQueue -notin @('Single','Bounds') -and $_.corridor -eq $Case) })
if (!$jobs.Count) { throw "Queue $selectedQueue has no jobs for the selected case." }
$duplicates = @($jobs | Group-Object id | Where-Object Count -gt 1)
if ($duplicates.Count) { throw "Repeated job IDs: $($duplicates.Name -join ', ')." }
if ($Action -eq 'Plan') {
    ConvertTo-Json -InputObject $jobs -Depth 10
    exit 0
}

$packageHash = Get-Sha $manifestPath
$commit = (Read-Json $manifestPath).gitCommitHash
[IO.Directory]::CreateDirectory($results) | Out-Null
$lock = [IO.File]::Open((Join-Path $results 'queue.lock'),'OpenOrCreate','ReadWrite','None')
try {
    # Detect a detached solver or validator left running if an earlier launcher was stopped.
    $prefix = [IO.Path]::GetFullPath($results).TrimEnd('\') + '\'
    $live = Get-CimInstance Win32_Process -Filter "Name = 'GurobiTimetablingResearch.exe' OR Name = 'GurobiTimetablingResearch.ReadOnlyValidation.exe'" | Where-Object {
        $_.ExecutablePath -in @($exe,$validator) -and $_.CommandLine -and
        $_.CommandLine.IndexOf($prefix,[StringComparison]::OrdinalIgnoreCase) -ge 0
    }
    if ($live) { throw "A prior native process still owns $results." }
    $preflight = Confirm-Package $jobs
    if ($Action -eq 'Preflight') { $preflight | ConvertTo-Json -Depth 12; exit 0 }
    foreach ($batch in ($jobs.batch | Select-Object -Unique)) {
        $batchJobs = @($jobs | Where-Object batch -eq $batch)
        if (!(Invoke-Queue $batchJobs)) { exit 1 }
    }
} finally { $lock.Dispose() }
exit 0
