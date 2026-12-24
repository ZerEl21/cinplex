using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

function Get-ApkCode([string] $File, [string] $Name) {
    $badging = & "$tools\aapt2.exe" dump badging $File
    if ($badging[0] -cnotmatch "^package: name='dev\.cinplex\.tv' versionCode='([0-9]+)' versionName='([^']+)'" -or
        $Name -cne "Cinplex-TV-$($Matches[2]).apk" -or $badging -match '^application-debuggable' -or
        !($badging -match "name='android.permission.REQUEST_INSTALL_PACKAGES'") -or
        !($badging -match "name='android.permission.UPDATE_PACKAGES_WITHOUT_USER_ACTION'")) {
        throw "Unexpected APK manifest: $Name"
    }
    return [int]$Matches[1]
}

function Confirm-TvContents([string] $File, [string] $Name, [int] $ExpectedCode) {
    if ((Get-Item -LiteralPath $File).Length -gt 256MB -or (Get-ApkCode $File $Name) -ne $ExpectedCode) {
        throw "Unexpected APK size or versionCode: $Name"
    }
    & "$tools\zipalign.exe" -c 4 $File
    $assets = "$src\android\app\src\main\assets"
    $expected = @{
        'Start.jpg' = "$assets\Start.jpg"; 'Connection.jpg' = "$assets\Connection.jpg"
        'licenses/LICENSE' = "$src\LICENSE"; 'licenses/Apache-2.0.txt' = "$src\licenses\Apache-2.0.txt"
    }
    foreach ($notice in 'components.txt','dolby-vision.txt','posters.txt') {
        $expected["licenses/$notice"] = "$assets\licenses\$notice"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($File)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -match '\.(mkv|dpapi|jks|keystore|p12|pfx|key|pem|db|log|local\.json)$') {
                throw "Unexpected APK entry: $($entry.FullName)"
            }
        }
        foreach ($path in $expected.Keys) {
            $entry = $zip.GetEntry("assets/$path")
            if (!$entry -or !$entry.Length) { throw "Missing APK asset: $path" }
            # В выпуске только сервера APK сверяется целиком с прошлым выпуском.
            # Текущие исходники (в том числе окончания строк лицензий) могут отличаться.
            if ($ServerOnly) { continue }
            $stream = $entry.Open()
            try { $hash = [Convert]::ToHexString([SHA256]::HashData($stream)) } finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath $expected[$path]).Hash) { throw "Changed APK asset: $path" }
        }
    } finally { $zip.Dispose() }
}

function Confirm-TvSignature([string] $File, [string] $Expected) {
    $output = & $java -jar "$tools\lib\apksigner.jar" verify --print-certs $File
    $signers = @($output -cmatch '^Signer #\d+ certificate SHA-256 digest: ')
    if ($signers.Count -ne 1 -or $signers[0] -ne "Signer #1 certificate SHA-256 digest: $Expected") {
        throw 'Unexpected Android signer.'
    }
}

function Write-SignedApk([string] $Unsigned, [string] $Destination) {
    $testStore = $null
    try {
        if ($Sign) {
            $publisherDir = Join-Path $env:LOCALAPPDATA 'CinplexPublisher'
            $keyStore = "$publisherDir\android-release.p12"
            $secret = [ProtectedData]::Unprotect([IO.File]::ReadAllBytes("$publisherDir\recovery-code.dpapi"),
                $null, [DataProtectionScope]::CurrentUser)
            try { $password = [Text.Encoding]::ASCII.GetString($secret) }
            finally { [Array]::Clear($secret, 0, $secret.Length) }
            $cert = [X509Certificate2]::new($keyStore, $password, [X509KeyStorageFlags]::EphemeralKeySet)
            try { $digest = $cert.GetCertHashString('SHA256') } finally { $cert.Dispose() }
            if ($digest -ne $publisher.androidCertificateSha256) { throw 'Unexpected Android signing key.' }
        } else {
            $testStore = [IO.Directory]::CreateTempSubdirectory('cinplex-tv-')
            $keyStore = Join-Path $testStore.FullName 'test.p12'
            $password = [Convert]::ToHexString([RandomNumberGenerator]::GetBytes(24))
            $key = [RSA]::Create(3072)
            try {
                $request = [CertificateRequest]::new('CN=Cinplex Test', $key, [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pkcs1)
                $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddDays(-1), [DateTimeOffset]::UtcNow.AddDays(30))
                try {
                    $digest = $cert.GetCertHashString('SHA256')
                    [IO.File]::WriteAllBytes($keyStore, $cert.Export([X509ContentType]::Pfx, $password))
                } finally { $cert.Dispose() }
            } finally { $key.Dispose() }
        }
        # Пароль получает только stdin дочернего процесса. Ни аргументов с паролем, ни файла пароля.
        $start = [Diagnostics.ProcessStartInfo]::new($java)
        $start.UseShellExecute = $false
        $start.RedirectStandardInput = $true
        $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
        foreach ($arg in '-jar',"$tools\lib\apksigner.jar",'sign','--ks',$keyStore,'--ks-type','PKCS12',
            '--ks-pass','stdin','--v4-signing-enabled','false','--out',$Destination,$Unsigned) {
            $start.ArgumentList.Add($arg)
        }
        $process = [Diagnostics.Process]::Start($start)
        try {
            $process.StandardInput.WriteLine($password)
            $process.StandardInput.Close()
            $process.WaitForExit()
            if ($process.ExitCode) { throw 'APK signing failed.' }
        } finally { $process.Dispose() }
        return $digest.ToLowerInvariant()
    } finally {
        $password = $null
        if ($testStore) {
            [IO.File]::Delete((Join-Path $testStore.FullName 'test.p12'))
            $testStore.Delete()
        }
    }
}
