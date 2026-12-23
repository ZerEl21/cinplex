#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Output,
    [string] $Compiler = 'ISCC.exe',
    [string] $FfmpegRoot,
    [ValidatePattern('^[A-Za-z0-9-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*$')]
    [string] $Repository = 'ZerEl21/cinplex',
    [string] $KeyFile = (Join-Path $env:LOCALAPPDATA 'CinplexPublisher\update-key.dpapi')
)

$ErrorActionPreference = 'Stop'
$compilerPath = (Get-Command $Compiler -CommandType Application | Select-Object -First 1).Source
$directory = [IO.Path]::GetFullPath($Output, $PWD.Path)
if (Test-Path -LiteralPath $directory) { throw 'Choose a new, empty output directory.' }
$payload = Join-Path $directory 'payload'
$release = Join-Path $directory 'release'
$project = [xml](Get-Content -Raw -LiteralPath "$PSScriptRoot\Cinplex.Server\Cinplex.Server.csproj")
$version = $project.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part server version.' }
if (!(Test-Path -LiteralPath $KeyFile -PathType Leaf)) {
    throw 'Signing key missing. Restore the original key. For the very first release only, use New-UpdateKey.ps1.'
}
[void][IO.Directory]::CreateDirectory($release)
& "$PSScriptRoot\Publish-Windows.ps1" -Output $payload -FfmpegRoot $FfmpegRoot -ForInstaller
$files = Get-ChildItem -LiteralPath $payload -File -Recurse
if ($files | Where-Object { $_.Name -match '\.(pdb|dpapi|jks|keystore|p12|key|pem|pfx|log|db|sqlite|sqlite3|local\.json)$' }) {
    throw 'Unexpected private or debug files in the server payload.'
}
$rsa = [Security.Cryptography.RSA]::Create()
try {
    $secret = [Security.Cryptography.ProtectedData]::Unprotect(
        [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $KeyFile).Path),
        $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    try {
        $length = 0
        $rsa.ImportPkcs8PrivateKey($secret, [ref]$length)
    } finally { [Array]::Clear($secret, 0, $secret.Length) }
    @{
        repository = $Repository
        publicKey = [Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo())
    } | ConvertTo-Json | Set-Content -LiteralPath "$payload\updates.json" -Encoding utf8NoBOM

    & $compilerPath /Qp "/DPayload=$payload" "/DReleaseVersion=$version" "/O$release" "$PSScriptRoot\Cinplex.iss"
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    $name = "Cinplex-Server-$version-win-x64.exe"
    $file = Join-Path $release $name
    $hasher = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    $stream = [IO.File]::OpenRead($file)
    try {
        $hasher.AppendData([Text.Encoding]::UTF8.GetBytes($name + [char]10))
        $buffer = [byte[]]::new(81920)
        while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $hasher.AppendData($buffer, 0, $read)
        }
        $digest = $hasher.GetHashAndReset()
    } finally {
        $stream.Dispose()
        $hasher.Dispose()
    }
    $signature = $rsa.SignHash($digest, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pss)
    [IO.File]::WriteAllBytes("$file.sig", $signature)
    Get-FileHash -LiteralPath $file, "$file.sig" | Select-Object Hash, Path
} finally { $rsa.Dispose() }
