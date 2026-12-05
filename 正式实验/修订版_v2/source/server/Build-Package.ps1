param(
    [Parameter(Mandatory=$true)][string]$OriginalArchive,
    [Parameter(Mandatory=$true)][string]$Revision,
    [Parameter(Mandatory=$true)][string]$PackageDirectory,
    [Parameter(Mandatory=$true)][string]$BuildDirectory,
    [Parameter(Mandatory=$true)][string]$ArchivePath
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'scripts/Server.Common.ps1')
$revisionRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$package = [IO.Path]::GetFullPath($PackageDirectory)
$build = [IO.Path]::GetFullPath($BuildDirectory)
$destination = [IO.Path]::GetFullPath($ArchivePath)
foreach ($path in @($package,$build,$destination)) {
    if (!$path.StartsWith($revisionRoot.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $path)) {
        throw "Use a new path under the revision root: $path"
    }
}
$commit = git -C $revisionRoot rev-parse --verify "$Revision^{commit}"
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[a-f0-9]{40}$') { throw 'Git revision is unavailable.' }
$prefix = (git -C $revisionRoot rev-parse --show-prefix).TrimEnd('/')
if ($LASTEXITCODE -ne 0 -or !$prefix) { throw 'Cannot identify the revision subtree.' }
[IO.Directory]::CreateDirectory($build) | Out-Null
$exportArchive = Join-Path $build 'frozen-source.zip'
$export = Join-Path $build 'frozen-source'
$repository = git -C $revisionRoot rev-parse --show-toplevel
if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve the Git repository root.' }
git -C $repository archive --format=zip -o $exportArchive $commit -- "$prefix/source/src" "$prefix/source/server"
if ($LASTEXITCODE -ne 0) { throw 'Git export failed.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($exportArchive,$export)
$exportRoot = Join-Path $export $prefix
$source = Join-Path $package 'source/src'
[IO.Directory]::CreateDirectory($source) | Out-Null
foreach ($project in @('GurobiTimetablingResearch','GurobiTimetablingResearch.ReadOnlyValidation')) {
    $projectSource = Join-Path (Join-Path $exportRoot 'source/src') $project
    $projectTarget = Join-Path $source $project
    [IO.Directory]::CreateDirectory($projectTarget) | Out-Null
    Get-ChildItem -LiteralPath $projectSource -Force |
        Where-Object Name -notin @('Tests','bin','obj') |
        Copy-Item -Destination $projectTarget -Recurse
}
$serverExport = Join-Path $exportRoot 'source/server'
foreach ($name in @('Run.ps1','server_config.json','README_服务器.txt','scripts')) {
    Copy-Item -LiteralPath (Join-Path $serverExport $name) -Destination $package -Recurse
}

# Copy the original standardized data bytes and independently compare the source stream hash.
$dataHashes = [ordered]@{}
$original = [IO.Compression.ZipFile]::OpenRead($OriginalArchive)
try {
    foreach ($entry in $original.Entries) {
        if (!$entry.FullName.StartsWith('data/',[StringComparison]::Ordinal) -or !$entry.Name) { continue }
        $target = [IO.Path]::GetFullPath((Join-Path $package $entry.FullName))
        if (!$target.StartsWith((Join-Path $package 'data') + '\',[StringComparison]::OrdinalIgnoreCase)) {
            throw "Invalid original dataset path: $($entry.FullName)"
        }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$target,$false)
        $stream=$entry.Open()
        $hasher=[Security.Cryptography.SHA256]::Create()
        try { $digest=[BitConverter]::ToString($hasher.ComputeHash($stream)).Replace('-','') }
        finally { $hasher.Dispose(); $stream.Dispose() }
        if ((Get-Sha $target) -ne $digest) { throw "Copied data hash mismatch: $($entry.FullName)" }
        $dataHashes[$entry.FullName]=$digest
    }
} finally { $original.Dispose() }
if ($dataHashes.Count -eq 0) { throw 'The original package contained no datasets.' }
$config = Read-Json (Join-Path $package 'server_config.json')
foreach ($case in $config.cases) {
    if (!(Test-Path -LiteralPath (Join-Path $package $case.path) -PathType Container)) { throw "Missing dataset $($case.path)" }
}

# Map every source and generated document to a virtual path so portable verification must use embedded bytes.
$projects = [ordered]@{
    'bin'='GurobiTimetablingResearch'
    'bin_validation'='GurobiTimetablingResearch.ReadOnlyValidation'
}
foreach ($entry in $projects.GetEnumerator()) {
    $project = Join-Path (Join-Path $source $entry.Value) ($entry.Value + '.csproj')
    $publish = Join-Path $package $entry.Key
    $artifacts = Join-Path $build $entry.Key
    $publishArgs = @('publish',$project,'-c','Release','-r','win-x64','--self-contained','false','--artifacts-path',$artifacts,
        '-o',$publish,'--nologo','-p:NuGetAudit=false','-p:DebugType=portable','-p:EmbedAllSources=true',
        '-p:EnableSourceControlManagerQueries=false',"-p:SourceRevisionId=$commit","-p:PathMap=$revisionRoot=/_/v2-frozen")
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "Release publish failed: $($entry.Value)" }
    foreach ($suffix in @('.dll','.exe','.pdb','.deps.json','.runtimeconfig.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $publish ($entry.Value + $suffix)))) { throw "Missing publish file: $($entry.Value)$suffix" }
    }
}
foreach ($name in @('gurobi100.dll','gurobi100.netstandard20.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path (Join-Path $package 'bin') $name))) { throw "Missing Gurobi runtime: $name" }
}

function Get-FileHashes([string]$Directory) {
    $base = $package.TrimEnd('\') + '\'
    $hashes = [ordered]@{}
    Get-ChildItem -LiteralPath $Directory -Recurse -File | Sort-Object FullName | ForEach-Object {
        $key = $_.FullName.Substring($base.Length).Replace('\','/')
        $hashes[$key] = Get-Sha $_.FullName
    }
    $hashes
}
Write-Json (Join-Path $package 'source_identity.json') ([ordered]@{
    tag='v2-frozen'; gitCommitHash=$commit; sourceOrigin='Git archive'; portablePdb='EmbeddedSourceAndVirtualPaths'
    files=(Get-FileHashes $source)
})
Write-Json (Join-Path $package 'package_manifest.json') ([ordered]@{
    tag='v2-frozen'; gitCommitHash=$commit; runtime='net8.0'; architecture='win-x64'; gurobi='10.0.1'
    originalArchiveSha256=(Get-Sha $OriginalArchive); originalDataFiles=$dataHashes; files=(Get-FileHashes $package)
})
$null = Assert-Package $package
[IO.Compression.ZipFile]::CreateFromDirectory($package,$destination,[IO.Compression.CompressionLevel]::Optimal,$false)
[pscustomobject]@{ gitCommitHash=$commit; archive=$destination; sha256=(Get-Sha $destination); dataFiles=$dataHashes.Count } |
    ConvertTo-Json
