using namespace System.Security.Cryptography
#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Output,
    [string] $Compiler = 'ISCC.exe',
    [Parameter(Mandatory)] [string] $ProbeRoot,
    [ValidatePattern('^[A-Za-z0-9-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*$')]
    [string] $Repository = 'ZerEl21/cinplex',
    [string] $KeyFile = (Join-Path $env:LOCALAPPDATA 'CinplexPublisher\update-key.dpapi'),
    [string] $ExpectedPublicKey,
    [switch] $TestKey
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\InstallerSignature.ps1"
$compilerPath = (Get-Command $Compiler -CommandType Application | Select-Object -First 1).Source
$directory = [IO.Path]::GetFullPath($Output, $PWD.Path)
if (Test-Path -LiteralPath $directory) { throw 'Choose a new, empty output directory.' }
$payload = Join-Path $directory 'payload'
$release = Join-Path $directory 'release'
$version = (Get-Content -Raw -LiteralPath "$PSScriptRoot\..\version.txt").Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part server version.' }
if (!$TestKey -and !(Test-Path -LiteralPath $KeyFile -PathType Leaf)) {
    throw 'Signing key missing. Restore the original key. For the very first release only, use New-UpdateKey.ps1.'
}
[void][IO.Directory]::CreateDirectory($release)
& "$PSScriptRoot\Publish-Windows.ps1" -Output $payload -ProbeRoot $ProbeRoot -ReleaseDirectory $release
$files = Get-ChildItem -LiteralPath $payload -File -Recurse
if ($files | Where-Object { $_.Name -match '\.(pdb|dpapi|jks|keystore|p12|key|pem|pfx|log|db|sqlite|sqlite3|local\.json)$|^\.env($|\.)|^updates\.json$' }) {
    throw 'Unexpected private or debug files in the server payload.'
}
if ([Reflection.AssemblyName]::GetAssemblyName("$payload\Cinplex.Server.dll").Version.ToString(3) -ne $version) {
    throw 'Server version mismatch.'
}
$rsa = [RSA]::Create(3072)
try {
    if (!$TestKey) {
        $secret = [ProtectedData]::Unprotect([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $KeyFile).Path),
            $null, [DataProtectionScope]::CurrentUser)
        try {
            $length = 0
            $rsa.ImportPkcs8PrivateKey($secret, [ref]$length)
        } finally { [Array]::Clear($secret, 0, $secret.Length) }
    }
    $publicKey = [Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo())
    if ($ExpectedPublicKey -and $publicKey -cne $ExpectedPublicKey) { throw 'Unexpected Windows signing key.' }
    [ordered]@{
        publicKey = $publicKey
        repository = $Repository
    } | ConvertTo-Json | Set-Content -LiteralPath "$payload\updates.json" -Encoding utf8NoBOM

    & $compilerPath /Qp "/DPayload=$payload" "/DReleaseVersion=$version" "/O$release" "$PSScriptRoot\Cinplex.iss"
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    $name = "Cinplex-Server-$version-win-x64.exe"
    $file = Join-Path $release $name
    $signature = $rsa.SignHash((Get-InstallerDigest $file), [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pss)
    [IO.File]::WriteAllBytes("$file.sig", $signature)
    Confirm-Installer $file $publicKey
    Get-FileHash -LiteralPath $file, "$file.sig" | Select-Object Hash, Path
} finally { $rsa.Dispose() }
