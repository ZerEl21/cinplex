# Для настоящего выпуска эталон — последний опубликованный комплект.
# Локальная копия ускоряет подготовку, но сама по себе не подтверждает происхождение.
function Get-PreviousRelease {
    if (!$Sign -and !$PreviousTest) { return }
    if ($Sign -and $version -eq '1.0.0') { return }
    $hashes = @{}
    if ($Sign) {
        $latest = Invoke-RestMethod -Uri "https://api.github.com/repos/$repo/releases/latest"
        if ($latest.draft -or $latest.prerelease -or $latest.tag_name -cnotmatch "^v($pattern)$") {
            throw 'Cannot determine the previous stable release.'
        }
        $prior = $Matches[1]
        $cache = "$root\$prior"
        $publicKey = $publisher.windowsPublicKey
        $certificate = $publisher.androidCertificateSha256
        foreach ($asset in $latest.assets) {
            if ($asset.digest -cnotmatch '^sha256:([a-f0-9]{64})$') { throw 'Missing release asset digest.' }
            $hashes.Add($asset.name, $Matches[1])
        }
    } else {
        $cache = (Resolve-Path -LiteralPath $PreviousTest).Path
        $report = Get-Content -Raw -LiteralPath "$cache.json" | ConvertFrom-Json -AsHashtable
        if ($report.signedForRelease) { throw 'Use an earlier test build.' }
        $prior = $report.version
        $hashes = $report.sha256
        $publicKey = $report.windowsPublicKey
        $certificate = $report.androidCertificateSha256
    }
    if ($prior -cnotmatch "^$pattern$" -or [version]$prior -ge [version]$version) {
        throw 'The release version must increase.'
    }
    $apks = @($hashes.Keys -cmatch '^Cinplex-TV-.*\.apk$')
    $installers = @($hashes.Keys -cmatch '^Cinplex-Server-.*-win-x64\.exe$')
    if ($apks.Count -ne 1 -or $installers.Count -ne 1) { throw 'Ambiguous previous release.' }
    $apk = $apks[0]
    $installer = $installers[0]
    if ($apk -cnotmatch "^Cinplex-TV-($pattern)\.apk$" -or [version]$Matches[1] -gt [version]$prior -or
        $installer -cnotmatch "^Cinplex-Server-($pattern)-win-x64\.exe$" -or [version]$Matches[1] -gt [version]$prior) {
        throw 'Invalid version in previous release.'
    }
    $files = @($apk)
    if ($TvOnly) { $files += @($installer, "$installer.sig", $archive) }
    $inputDir = [IO.Directory]::CreateDirectory("$work\previous").FullName
    foreach ($file in $files) {
        if (!$hashes[$file]) { throw "Missing previous file: $file" }
        $path = "$inputDir\$file"
        if (Test-Path -LiteralPath "$cache\$file" -PathType Leaf) {
            Copy-Item -LiteralPath "$cache\$file" -Destination $path
        } elseif ($Sign) {
            Invoke-WebRequest -Uri "https://github.com/$repo/releases/download/v$prior/$file" -OutFile $path
        } else { throw "Missing test file: $file" }
        if ((Get-FileHash -LiteralPath $path).Hash -ne $hashes[$file]) { throw "Modified previous file: $file" }
    }
    # Код сравниваем с реально выпущенным APK, даже если его версия старше тега.
    Confirm-TvSignature "$inputDir\$apk" $certificate
    $previousCode = Get-ApkCode "$inputDir\$apk" $apk
    if ($ServerOnly) { Copy-Item -LiteralPath "$inputDir\$apk" -Destination $stage }
    if ($TvOnly) {
        Confirm-Installer "$inputDir\$installer" $publicKey
        foreach ($file in $installer, "$installer.sig", $archive) {
            Copy-Item -LiteralPath "$inputDir\$file" -Destination $stage
        }
    }
    return @{ Version = $prior; Apk = $apk; Installer = $installer; Code = $previousCode
        PublicKey = $publicKey; Certificate = $certificate; Hashes = $hashes }
}
