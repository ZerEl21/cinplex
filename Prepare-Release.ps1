#Requires -Version 7.4
[CmdletBinding(DefaultParameterSetName = 'Both')]
param(
    [switch] $Sign,
    [Parameter(ParameterSetName = 'Server')] [switch] $ServerOnly,
    [Parameter(ParameterSetName = 'Tv')] [switch] $TvOnly,
    [string] $PreviousTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $true
if ($Sign -and $PreviousTest) { throw 'Test files cannot be used for a public release.' }
if ($PreviousTest) { $PreviousTest = (Resolve-Path -LiteralPath $PreviousTest).Path }
$originalEnvironment = @{}
Push-Location -LiteralPath $PSScriptRoot
try {
    $commit = git rev-parse --verify HEAD
    if ($Sign -and (git status --porcelain --untracked-files=all)) {
        throw 'Commit the reviewed sources before signing.'
    }
    $settings = @{}
    if (Test-Path -LiteralPath release.local.json) {
        $settings = Get-Content -Raw -LiteralPath release.local.json | ConvertFrom-Json -AsHashtable
    }
    function Get-BuildPath($Name, $Default) {
        $path = $settings[$Name] ?? $Default
        if (!$path) { throw "Set $Name in release.local.json." }
        return (Resolve-Path -LiteralPath $path).Path
    }
    $probe = Get-BuildPath 'ProbeRoot' $env:CINPLEX_PROBE_ROOT
    if (!$TvOnly) {
        $compiler = if ($settings['Compiler']) { Get-BuildPath 'Compiler' $null } else { (Get-Command ISCC.exe).Source }
    }
    foreach ($name in 'JAVA_HOME','ANDROID_HOME','ANDROID_USER_HOME','GRADLE_USER_HOME','CINPLEX_TEST_FFPROBE') {
        $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
        if ($settings[$name]) { [Environment]::SetEnvironmentVariable($name, (Get-BuildPath $name $null)) }
    }
    $java = Get-BuildPath 'Java' "$env:JAVA_HOME\bin\java.exe"
    $tools = Get-BuildPath 'BuildTools' "$env:ANDROID_HOME\build-tools\36.0.0"
    $work = [IO.Directory]::CreateDirectory("$PSScriptRoot\temp\builds\$([guid]::NewGuid().ToString('N').Substring(0,12))").FullName
    $src = "$work\src"
    if ($Sign) {
        git archive --format=zip "--output=$work\source.zip" $commit
        [IO.Compression.ZipFile]::ExtractToDirectory("$work\source.zip", $src)
    } else {
        # Пробный запуск допускает ещё не закоммиченные правки. Исключаем локальные сборки.
        foreach ($file in (git -c core.quotepath=false ls-files --cached --others --exclude-standard)) {
            if (Test-Path -LiteralPath $file -PathType Leaf) {
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName("$src\$file"))
                Copy-Item -LiteralPath $file -Destination "$src\$file"
            }
        }
    }
    $version = (Get-Content -Raw -LiteralPath "$src\version.txt").Trim()
    $pattern = '(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}'
    if ($version -cnotmatch "^$pattern$" -or ($version.Split('.') | Where-Object { [int]$_ -gt 65534 })) {
        throw 'Invalid version.txt.'
    }
    if ($Sign -and (git tag --list "v$version")) { throw "Tag v$version already exists." }
    $root = if ($Sign) { "$PSScriptRoot\temp\releases" } else { "$work\test" }
    $final = "$root\$version"
    if (Test-Path -LiteralPath $final) { throw "Already prepared: $final" }
    $stage = [IO.Directory]::CreateDirectory("$work\assets").FullName
    $publisher = Get-Content -Raw -LiteralPath "$src\release\publisher.json" | ConvertFrom-Json
    $repo = $publisher.repository
    $windowsKey = $publisher.windowsPublicKey
    $tvCert = $publisher.androidCertificateSha256
    if (!$windowsKey -or $tvCert -cnotmatch '^[a-f0-9]{64}$' -or $repo -cnotmatch '^[A-Za-z0-9-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*$' -or
        !(Select-String -SimpleMatch -CaseSensitive -Quiet -Pattern "REPOSITORY = ""$repo""" -LiteralPath "$src\android\app\src\main\java\dev\cinplex\tv\TvRelease.kt")) {
        throw 'Check publisher.json and the TV update repository.'
    }
    . "$src\server\InstallerSignature.ps1"
    . "$src\release\Android.ps1"
    . "$src\release\Previous.ps1"
    Write-Host "Cinplex $version | HEAD $commit | Sign: $Sign | $work"
    $archive = 'ffprobe-9.1-sources.zip'
    $manifest = Get-Content -LiteralPath "$src\server\ffprobe\bundle.sha256"
    foreach ($line in $manifest) {
        $hash, $file = $line -split '  ', 2
        if ((Get-FileHash -LiteralPath "$probe\$file").Hash -ne $hash) { throw "Invalid ffprobe file: $file" }
    }
    $env:CINPLEX_TEST_FFPROBE = "$probe\tools\ffprobe.exe"
    $serverName = "Cinplex-Server-$version-win-x64.exe"
    $tvName = "Cinplex-TV-$version.apk"
    $previous = Get-PreviousRelease
    if (!$previous -and ($ServerOnly -or $TvOnly)) { throw 'Both applications are required for the first release.' }
    if ($previous) {
        if ($ServerOnly) {
            $tvName = $previous.Apk
            $tvCert = $previous.Certificate
        }
        if ($TvOnly) {
            $serverName = $previous.Installer
            $windowsKey = $previous.PublicKey
        }
    }
    $code = [int]([regex]::Match((Get-Content -Raw -LiteralPath "$src\android\app\build.gradle.kts"),
        '(?m)^\s*versionCode\s*=\s*(\d+)\s*$').Groups[1].Value)
    if ($code -lt 1 -or ($previous -and $ServerOnly -and $code -ne $previous.Code) -or
        ($previous -and !$ServerOnly -and $code -le $previous.Code)) {
        throw 'Increase versionCode only when building a new APK.'
    }

    $checks = [ordered]@{}
    Push-Location -LiteralPath $src
    try {
        if (!$TvOnly) {
            dotnet test -c Release
            $checks.serverTests = 'passed'
        }
        if (!$ServerOnly) {
            dotnet build server/Cinplex.PlaybackCheck -c Release
            Push-Location android
            try {
                $gradleOptions = @('--no-daemon','--max-workers=3','-PcheckServer','-PseekBufferMs=500')
                if ($settings['Offline']) { $gradleOptions += '--offline' }
                .\gradlew.bat @gradleOptions testReleaseUnitTest lintRelease assembleRelease
            } finally { Pop-Location }
            $results = 'android\app\build\test-results\testReleaseUnitTest\TEST-dev.cinplex.tv.ServerContractTest.xml'
            $suite = ([xml](Get-Content -Raw -LiteralPath $results)).testsuite
            if ([int]$suite.tests -lt 2 -or [int]$suite.skipped -ne 0) { throw 'Missing server integration tests.' }
            $checks.tvTests = 'passed'
            $checks.serverContractTests = [int]$suite.tests
            $checks.lintRelease = 'passed'
            $unsigned = "$src\android\app\build\outputs\apk\release\app-release-unsigned.apk"
            Confirm-TvContents $unsigned $tvName $code
        }
        if (!$TvOnly) {
            $params = @{ Output = "$work\server"; Compiler = $compiler; ProbeRoot = $probe; Repository = $repo; TestKey = !$Sign }
            if ($Sign) { $params.ExpectedPublicKey = $windowsKey }
            & .\server\Build-Installer.ps1 @params
            $config = Get-Content -Raw -LiteralPath "$work\server\payload\updates.json" | ConvertFrom-Json
            if (!$Sign) { $windowsKey = $config.publicKey }
            if ($config.repository -cne $repo -or $config.publicKey -cne $windowsKey) { throw 'Unexpected updates.json.' }
            foreach ($file in $serverName, "$serverName.sig", $archive) {
                Copy-Item -LiteralPath "$work\server\release\$file" -Destination $stage
            }
        }
        if (!$ServerOnly) {
            $tvCert = Write-SignedApk $unsigned "$stage\$tvName"
        }
    } finally { Pop-Location }

    Confirm-Installer "$stage\$serverName" $windowsKey
    Confirm-TvSignature "$stage\$tvName" $tvCert
    Confirm-TvContents "$stage\$tvName" $tvName $code
    if ("$((Get-FileHash -LiteralPath "$stage\$archive").Hash)  $archive" -notin $manifest) {
        throw 'Wrong ffprobe source archive.'
    }
    $names = @($serverName, "$serverName.sig", $tvName, $archive)
    $hashes = [ordered]@{}
    foreach ($file in $names) { $hashes[$file] = (Get-FileHash -LiteralPath "$stage\$file").Hash.ToLowerInvariant() }
    $carried = if ($ServerOnly) { $tvName } elseif ($TvOnly) { $serverName, "$serverName.sig", $archive }
    foreach ($file in $carried) {
        if ($hashes[$file] -ne $previous.Hashes[$file]) { throw "Changed during preparation: $file" }
    }
    $lines = $names | ForEach-Object { "$($hashes[$_])  $_" }
    [IO.File]::WriteAllText("$stage\SHA256SUMS.txt", ($lines -join "`n") + "`n", [Text.Encoding]::ASCII)
    $hashes['SHA256SUMS.txt'] = (Get-FileHash -LiteralPath "$stage\SHA256SUMS.txt").Hash.ToLowerInvariant()
    if (@(Get-ChildItem -LiteralPath $stage -Force).Count -ne 5) { throw 'Unexpected release contents.' }
    [void][IO.Directory]::CreateDirectory($root)
    [ordered]@{
        version = $version; commit = $commit; signedForRelease = [bool]$Sign
        build = $PSCmdlet.ParameterSetName; versionCode = $code; checks = $checks
        previous = if ($previous) { $previous.Version } else { $null }
        windowsPublicKey = $windowsKey; androidCertificateSha256 = $tvCert; sha256 = $hashes
    } | ConvertTo-Json | Set-Content -LiteralPath "$root\$version.json" -Encoding utf8NoBOM
    [IO.Directory]::Move($stage, $final)
    if (!$Sign) { Write-Warning 'TEST SIGNATURES. Do not publish or install on working devices.' }
    Write-Host "Verified: $final"
} finally {
    foreach ($name in $originalEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $originalEnvironment[$name]) }
    Pop-Location
}
