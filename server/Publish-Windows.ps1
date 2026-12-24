#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ProbeRoot,
    [Parameter(Mandatory)] [string] $Output,
    [string] $ReleaseDirectory
)

$ErrorActionPreference = 'Stop'
$Output = [IO.Path]::GetFullPath($Output, $PWD.Path)
if ($ReleaseDirectory) { $ReleaseDirectory = [IO.Path]::GetFullPath($ReleaseDirectory, $PWD.Path) }
if (Test-Path -LiteralPath (Join-Path $Output 'tools')) {
    throw 'Choose a new output directory to avoid mixing tools from different builds.'
}

# Для выпуска доверяем только суммам проверенного комплекта из репозитория.
# В локальной сборке можно проверить свою пересобранную версию до её приёмки.
$manifest = if ($ReleaseDirectory) { "$PSScriptRoot\ffprobe\bundle.sha256" } else { Join-Path $ProbeRoot 'bundle.sha256' }
$files = foreach ($line in Get-Content -LiteralPath $manifest) {
    if ($line -notmatch '^([A-Fa-f0-9]{64})  (tools/(?:licenses/)?[\w-]+(?:\.[\w-]+)+|ffprobe-9\.1-sources\.zip)$') {
        throw 'Invalid ffprobe manifest.'
    }
    $sha, $name = $Matches[1], $Matches[2]
    $path = Join-Path $ProbeRoot $name
    if ((Get-FileHash -LiteralPath $path).Hash -ne $sha) { throw "ffprobe checksum mismatch: $name" }
    [pscustomobject]@{ Name = $name; Path = $path; Hash = $sha }
}
foreach ($required in 'tools/ffprobe.exe', 'tools/NOTICE.txt', 'tools/licenses/FFmpeg-LGPL-2.1.txt', 'ffprobe-9.1-sources.zip') {
    if ($required -notin $files.Name) { throw "Missing ffprobe component: $required" }
}

$options = @()
if ($ReleaseDirectory) {
    $options = @('-p:DebugType=None', '-p:DebugSymbols=false', '-p:IncludeSourceRevisionInInformationalVersion=false',
        '-p:PublishRepositoryUrl=false', '-p:ContinuousIntegrationBuild=true')
}
dotnet publish "$PSScriptRoot\Cinplex.Server" -c Release -r win-x64 --self-contained true -o $Output @options
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

foreach ($file in $files) {
    if ($file.Name.StartsWith('tools/')) {
        $target = Join-Path $Output $file.Name
    } elseif ($ReleaseDirectory) {
        $target = Join-Path $ReleaseDirectory $file.Name
    } else {
        continue
    }
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath $file.Path -Destination $target
    if ((Get-FileHash -LiteralPath $target).Hash -ne $file.Hash) { throw "Copy failed: $($file.Name)" }
}
Get-Content -LiteralPath (Join-Path $Output 'tools\ffprobe-version.txt') -TotalCount 1
