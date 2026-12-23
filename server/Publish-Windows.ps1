# Local win-x64 build with the static Gyan Essentials distribution.
[CmdletBinding()]
param(
    [string] $FfmpegRoot,
    [string] $Output = 'temp\win-x64-stage4-5',
    [switch] $ForInstaller
)

$ErrorActionPreference = 'Stop'
if (-not $FfmpegRoot) {
    $installed = (Get-Command ffprobe.exe -CommandType Application | Select-Object -First 1).Source
    $FfmpegRoot = Split-Path -Parent (Split-Path -Parent $installed)
}
$probe = Get-Item -LiteralPath (Join-Path $FfmpegRoot 'bin\ffprobe.exe')
$license = Get-Item -LiteralPath (Join-Path $FfmpegRoot 'LICENSE')
$readme = Get-Item -LiteralPath (Join-Path $FfmpegRoot 'README.txt')
$version = (& $probe.FullName -version)[0]
if ($LASTEXITCODE -ne 0 -or $version -notmatch 'essentials_build-www\.gyan\.dev') {
    throw 'Expected a static ffprobe from Gyan Essentials.'
}

$options = @()
if ($ForInstaller) {
    $options = @('-p:DebugType=None', '-p:DebugSymbols=false', '-p:IncludeSourceRevisionInInformationalVersion=false',
        '-p:PublishRepositoryUrl=false', '-p:ContinuousIntegrationBuild=true')
}
dotnet publish "$PSScriptRoot\Cinplex.Server" -c Release -r win-x64 --self-contained true -o $Output @options
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$tools = New-Item -ItemType Directory -Force -Path (Join-Path $Output 'tools')
Copy-Item -LiteralPath $probe.FullName, $license.FullName, $readme.FullName -Destination $tools.FullName
$binary = Join-Path $tools.FullName 'ffprobe.exe'
$sha = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash
if ($sha -ne (Get-FileHash -LiteralPath $probe.FullName -Algorithm SHA256).Hash) {
    throw 'ffprobe checksum mismatch.'
}
@($version, "SHA256 $sha") | Set-Content -LiteralPath (Join-Path $tools.FullName 'ffprobe-version.txt') -Encoding ascii
Write-Output "$version ($sha)"
