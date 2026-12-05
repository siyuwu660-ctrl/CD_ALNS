param(
    [string]$OriginalArchive,
    [string]$QuotaArchive,
    [string]$WavesArchive,
    [Parameter(Mandatory=$true)][string]$Revision,
    [Parameter(Mandatory=$true)][string]$PackageDirectory,
    [Parameter(Mandatory=$true)][string]$BuildDirectory,
    [Parameter(Mandatory=$true)][string]$ArchivePath
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts/Server.Common.ps1')
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Copy each selected original data member as a stream and verify its original and extracted hashes.
# Return source archive identities, one provenance record per dataset and the file-level hashes.
function Copy-FrozenDatasets($Cases,$ArchivePaths,[string]$Package) {
    $archiveHashes = [ordered]@{}
    $datasets = [ordered]@{}
    $fileHashes = [ordered]@{}
    foreach ($group in @('standard','quota','waves')) {
        $selected = @($Cases | Where-Object sourceArchive -eq $group)
        $expectedCount = switch ($group) { 'standard' { 3 } 'quota' { 2 } 'waves' { 12 } }
        if ($selected.Count -ne $expectedCount) {
            throw "Invalid number of $group datasets: $($selected.Count), expected $expectedCount."
        }
        $archivePath = $ArchivePaths[$group]
        $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
        try {
            $archiveHashes[$group] = [ordered]@{ name=[IO.Path]::GetFileName($archivePath); sha256=(Get-Sha $archivePath) }
            $sourceManifest = $archive.GetEntry('package_manifest.json')
            if (!$sourceManifest) { throw "Missing original package manifest: $archivePath" }
            $reader = New-Object IO.StreamReader($sourceManifest.Open())
            try { $sourceFiles = ($reader.ReadToEnd() | ConvertFrom-Json).files.PSObject.Properties }
            finally { $reader.Dispose() }
            foreach ($case in $selected) {
                $prefix = $case.path + '/'
                $dataRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($Package,$case.path))
                if (!$dataRoot.StartsWith((Join-Path $Package 'data') + '\',[StringComparison]::OrdinalIgnoreCase)) {
                    throw "Invalid dataset path: $($case.path)"
                }
                $members = @($archive.Entries | Where-Object {
                    $_.Name -and $_.FullName.StartsWith($prefix,[StringComparison]::Ordinal)
                } | Sort-Object FullName)
                if ($members.Count -ne 17) { throw "Unexpected data file count in $archivePath for $($case.path): $($members.Count)." }
                [IO.Directory]::CreateDirectory($dataRoot) | Out-Null
                foreach ($member in $members) {
                    $relative = $member.FullName.Substring($prefix.Length)
                    if ($relative -ne $member.Name -or $relative -notmatch '\.csv$' -or $fileHashes.Contains($member.FullName)) {
                        throw "Unexpected or repeated data member: $($member.FullName)"
                    }
                    $target = Join-Path $dataRoot $relative
                    # Compare a digest from the original ZIP stream to its source manifest and to the extracted file.
                    $stream = $member.Open()
                    $hasher = [Security.Cryptography.SHA256]::Create()
                    try { $digest = [BitConverter]::ToString($hasher.ComputeHash($stream)).Replace('-','') }
                    finally { $hasher.Dispose(); $stream.Dispose() }
                    if ($digest -ne $sourceFiles[$member.FullName].Value) { throw "Original data hash mismatch: $($member.FullName)" }
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($member,$target,$false)
                    if ((Get-Sha $target) -ne $digest) { throw "Extracted data hash mismatch: $($member.FullName)" }
                    $fileHashes[$member.FullName] = $digest
                }
                $datasets.Add($case.id,[ordered]@{ path=$case.path; sourceArchive=$group; files=$members.Count })
            }
        } finally { $archive.Dispose() }
    }
    if ($datasets.Count -ne 17 -or $fileHashes.Count -ne 289) { throw 'Expected 17 frozen datasets and 289 data files.' }
    [pscustomobject]@{ archives=$archiveHashes; datasets=$datasets; files=$fileHashes }
}

# Hash regular files rooted at Directory and retain their forward-slash names relative to the package.
function Get-PackageHashes([string]$Package,[string]$Directory) {
    $base = $Package.TrimEnd('\') + '\'
    $hashes = [ordered]@{}
    Get-ChildItem -LiteralPath $Directory -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        $key = $_.FullName.Substring($base.Length).Replace('\','/')
        $hashes[$key] = Get-Sha $_.FullName
    }
    $hashes
}

$revisionRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$package = [IO.Path]::GetFullPath($PackageDirectory)
$build = [IO.Path]::GetFullPath($BuildDirectory)
$destination = [IO.Path]::GetFullPath($ArchivePath)
$paths = @($package,$build,$destination)
foreach ($path in $paths) {
    if (!$path.StartsWith($revisionRoot.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $path)) {
        throw "Use a new path under the revision root: $path"
    }
    if (@($paths | Where-Object { $_ -eq $path }).Count -ne 1 -or
        ($paths | Where-Object { $_ -ne $path -and $_.StartsWith($path.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase) })) {
        throw "Build, package and ZIP paths must be distinct and disjoint: $path"
    }
    $parent = Split-Path -Parent $path
    while ($parent -ne $revisionRoot) {
        if ((Test-Path -LiteralPath $parent) -and
            ((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Output must not pass through a junction or symbolic link: $parent"
        }
        $parent = Split-Path -Parent $parent
    }
}

$commit = git -C $revisionRoot rev-parse --verify "$Revision^{commit}"
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[a-f0-9]{40}$') { throw 'Git revision is unavailable.' }
$prefix = (git -C $revisionRoot rev-parse --show-prefix).TrimEnd('/')
if ($LASTEXITCODE -ne 0 -or !$prefix) { throw 'Cannot identify the revision subtree.' }
$repository = git -C $revisionRoot rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve the Git repository root.' }
[IO.Directory]::CreateDirectory($build) | Out-Null
$exportPath = Join-Path $build 'frozen-source.zip'
git -C $repository archive --format=zip -o $exportPath $commit -- "$prefix/source/src" "$prefix/source/server"
if ($LASTEXITCODE -ne 0) { throw 'Git export failed.' }

# Extract only runtime scripts and production source files from the selected Git object.
$source = Join-Path $package 'source/src'
[IO.Directory]::CreateDirectory($source) | Out-Null
$projects = [ordered]@{
    'bin'='GurobiTimetablingResearch'
    'bin_validation'='GurobiTimetablingResearch.ReadOnlyValidation'
}
$export = [IO.Compression.ZipFile]::OpenRead($exportPath)
try {
    foreach ($entry in $export.Entries) {
        if (!$entry.Name -or !$entry.FullName.StartsWith("$prefix/source/",[StringComparison]::Ordinal)) { continue }
        $relative = $entry.FullName.Substring($prefix.Length + 1)
        if (($relative -split '/') -match '^(Tests|bin|obj)$') { continue }
        if ($relative -match '^source/src/([^/]+)/') {
            if ($projects.Values -notcontains $Matches[1]) { continue }
        } elseif ($relative -match '^source/server/(Run\.ps1|server_config\.json|README_[^/]+\.txt|scripts/[^/]+\.ps1)$') {
            $relative = $relative.Substring('source/server/'.Length)
        } else { continue }
        $target = [IO.Path]::GetFullPath([IO.Path]::Combine($package,$relative))
        if (!$target.StartsWith($package.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase)) {
            throw "Invalid source member: $($entry.FullName)"
        }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$target,$false)
    }
} finally { $export.Dispose() }

$config = Read-Json (Join-Path $package 'server_config.json')
$originalRoot = Split-Path -Parent $revisionRoot
$originals = @{
    standard=$(if ($OriginalArchive) { $OriginalArchive } else { Join-Path $originalRoot $config.originalArchives.standard })
    quota=$(if ($QuotaArchive) { $QuotaArchive } else { Join-Path $originalRoot $config.originalArchives.quota })
    waves=$(if ($WavesArchive) { $WavesArchive } else { Join-Path $originalRoot $config.originalArchives.waves })
}
$data = Copy-FrozenDatasets $config.cases $originals $package

# Use separate virtual roots for production source and compiler-generated documents.
# MSBuild decodes the escaped comma inside the PathMap property value.
foreach ($entry in $projects.GetEnumerator()) {
    $project = Join-Path (Join-Path $source $entry.Value) ($entry.Value + '.csproj')
    $publish = Join-Path $package $entry.Key
    $artifacts = Join-Path $build $entry.Key
    $generatedPath = Join-Path $artifacts 'obj'
    $pathMap = "$generatedPath=/_/v2.1-frozen/generated%2C$source=/_/v2.1-frozen/source/src"
    $publishArgs = @('publish',$project,'-c','Release','-r','win-x64','--self-contained','false','--artifacts-path',$artifacts,
        '-o',$publish,'--nologo','-p:NuGetAudit=false','-p:DebugType=portable','-p:EmbedAllSources=true',
        '-p:EnableSourceControlManagerQueries=false',"-p:SourceRevisionId=$commit","-p:PathMap=$pathMap")
    & dotnet @publishArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Release publish failed: $($entry.Value)" }
    foreach ($suffix in @('.dll','.exe','.pdb','.deps.json','.runtimeconfig.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $publish ($entry.Value + $suffix)))) { throw "Missing publish file: $($entry.Value)$suffix" }
    }
}
foreach ($name in @('gurobi100.dll','gurobi100.netstandard20.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path (Join-Path $package 'bin') $name))) { throw "Missing Gurobi runtime: $name" }
}

Write-Json (Join-Path $package 'source_identity.json') ([ordered]@{
    tag='v2.1-frozen'; gitCommitHash=$commit; sourceOrigin='Git archive'; portablePdb='EmbeddedSourceAndVirtualPaths'
    files=(Get-PackageHashes $package $source)
})
Write-Json (Join-Path $package 'package_manifest.json') ([ordered]@{
    tag='v2.1-frozen'; gitCommitHash=$commit; runtime='net8.0'; architecture='win-x64'; gurobi='10.0.1'
    originalArchives=$data.archives; datasets=$data.datasets; originalDataFiles=$data.files
    files=(Get-PackageHashes $package $package)
})
$null = Assert-Package $package
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
$pendingArchive = $destination + '.partial'
[IO.Compression.ZipFile]::CreateFromDirectory($package,$pendingArchive,[IO.Compression.CompressionLevel]::Optimal,$false)
[IO.File]::Move($pendingArchive,$destination)
[pscustomobject]@{
    gitCommitHash=$commit; archive=$destination; sha256=(Get-Sha $destination)
    datasets=$data.datasets.Count; dataFiles=$data.files.Count
} | ConvertTo-Json
