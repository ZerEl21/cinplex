using namespace System.Security.Cryptography

# Имя вложения связывает подпись с версией. Тег выпуска может быть новее.
function Get-InstallerDigest([string] $File) {
    $hasher = [IncrementalHash]::CreateHash([HashAlgorithmName]::SHA256)
    $stream = [IO.File]::OpenRead($File)
    try {
        $hasher.AppendData([Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFileName($File) + [char]10))
        $buffer = [byte[]]::new(81920)
        while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $hasher.AppendData($buffer, 0, $read)
        }
        return ,$hasher.GetHashAndReset()
    } finally {
        $stream.Dispose()
        $hasher.Dispose()
    }
}

function Confirm-Installer([string] $File, [string] $PublicKey) {
    $name = [IO.Path]::GetFileName($File)
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($File)
    $version = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)"
    if ($name -cne "Cinplex-Server-$version-win-x64.exe" -or $info.FilePrivatePart -ne 0 -or
        (Get-Item -LiteralPath $File).Length -gt 512MB) { throw "Invalid installer: $name" }
    $rsa = [RSA]::Create()
    try {
        $length = 0
        $rsa.ImportSubjectPublicKeyInfo([Convert]::FromBase64String($PublicKey), [ref]$length)
        if (!$rsa.VerifyHash((Get-InstallerDigest $File), [IO.File]::ReadAllBytes("$File.sig"),
            [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pss)) { throw "Invalid signature: $name" }
    } finally { $rsa.Dispose() }
}
