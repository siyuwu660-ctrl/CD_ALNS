function Get-Sha($Path) {
    $stream=[IO.File]::OpenRead($Path); $hasher=[Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hasher.ComputeHash($stream)).Replace("-", "") }
    finally { $hasher.Dispose(); $stream.Dispose() }
}

function Read-Json($Path) { Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json }

function Write-Json($Path, $Value) {
    $temp = $Path + '.tmp'
    $text = ConvertTo-Json -InputObject $Value -Depth 60
    [IO.File]::WriteAllText($temp, $text, (New-Object -TypeName System.Text.UTF8Encoding -ArgumentList $false))
    if (Test-Path -LiteralPath $Path) { [IO.File]::Replace($temp, $Path, [NullString]::Value) }
    else { [IO.File]::Move($temp, $Path) }
}

function Quote-Argument([string]$Value) {
    # CommandLineToArgvW quoting; process launch never passes through cmd.exe.
    return '"' + ([regex]::Replace([regex]::Replace($Value, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1')) + '"'
}

function Get-VerifiedAcceptance($Output,[string]$AcceptanceName) {
    $base = [IO.Path]::GetFullPath($Output).TrimEnd('\') + '\'
    foreach ($relative in @($AcceptanceName)) {
        $file = Join-Path $base $relative
        if (!(Test-Path -LiteralPath $file)) { continue }
        try {
            $a = Read-Json $file; $r = $a.readback
            if ($r.passed -ne $true -or $r.fixedAssignmentValid -ne $true) { continue }
            $snap = [IO.Path]::GetFullPath($r.snapshotPath)
            if (!$snap.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) { continue }
            if ((Get-Sha $snap) -ne $r.snapshotSha256) { continue }
            $a | Add-Member -NotePropertyName acceptanceFile -NotePropertyValue $file -Force
            return $a
        } catch { continue }
    }
    return $null
}

function Assert-Package($Root) {
    $manifest = Read-Json (Join-Path $Root 'package_manifest.json')
    foreach ($entry in $manifest.files.PSObject.Properties) {
        $path = [IO.Path]::GetFullPath((Join-Path $Root $entry.Name))
        if (!$path.StartsWith($Root.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid package path' }
        if ((Get-Sha $path) -ne $entry.Value) { throw "Package hash mismatch: $($entry.Name)" }
    }
    foreach ($dir in @('bin','bin_validation','data','source','scripts')) {
        $actual = @(Get-ChildItem -LiteralPath (Join-Path $Root $dir) -Recurse -File)
        $expected = @($manifest.files.PSObject.Properties | Where-Object { $_.Name.StartsWith($dir + '/') })
        if ($actual.Count -ne $expected.Count) { throw "Unexpected file set: $dir" }
    }
    return $manifest
}