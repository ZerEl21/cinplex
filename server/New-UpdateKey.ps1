#Requires -Version 7.4
# Run once as the Windows user who will sign the releases.
[CmdletBinding()]
param(
    [string] $KeyFile = (Join-Path $env:LOCALAPPDATA 'CinplexPublisher\update-key.dpapi')
)

$ErrorActionPreference = 'Stop'
$path = [IO.Path]::GetFullPath($KeyFile, $PWD.Path)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
$rsa = [Security.Cryptography.RSA]::Create(3072)
try {
    $secret = $rsa.ExportPkcs8PrivateKey()
    $sealed = [Security.Cryptography.ProtectedData]::Protect(
        $secret, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($sealed, 0, $sealed.Length) } finally { $stream.Dispose() }
    'Created a protected Cinplex update signing key for this Windows user.'
} finally {
    if ($secret) { [Array]::Clear($secret, 0, $secret.Length) }
    $rsa.Dispose()
}
