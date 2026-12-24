#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Output,
    [string] $Sources = (Join-Path $PSScriptRoot 'sources'),
    [ValidateRange(1, 32)] [int] $Jobs = 6
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($Output, $PWD.Path)
if (Test-Path -LiteralPath $root) { throw 'Choose a new directory for the ffprobe package.' }
$recipe = Join-Path $root 'recipe'
$archives = Join-Path $recipe 'sources'
$tools = Join-Path $root 'tools'
[void][IO.Directory]::CreateDirectory($archives)
[void][IO.Directory]::CreateDirectory($tools)
foreach ($file in 'Dockerfile', 'Build-Ffprobe.ps1', 'build.sh', 'notices.py', 'sources.txt', 'README.md', 'NOTICE.txt') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $recipe
}
foreach ($line in Get-Content -LiteralPath "$recipe\sources.txt") {
    $sha, $url = $line.Split(' ')
    $name = [IO.Path]::GetFileName($url)
    $source = Join-Path $Sources $name
    $archive = Join-Path $archives $name
    if (Test-Path -LiteralPath $source -PathType Leaf) {
        Copy-Item -LiteralPath $source -Destination $archive
    } else {
        curl.exe --fail --silent --show-error --location --proto '=https' --retry 2 --output $archive $url
        if ($LASTEXITCODE) { throw "Download failed: $name" }
    }
    if ((Get-FileHash -LiteralPath $archive).Hash -ne $sha) { throw "Source checksum mismatch: $name" }
}

# В Docker передаём только рецепт и четыре проверенных архива.
$image = 'cinplex-ffprobe:9.1'
Get-Content -Raw -LiteralPath "$recipe\Dockerfile" | docker build --platform linux/amd64 --tag $image -
if ($LASTEXITCODE) { throw 'Toolchain build failed.' }
docker run --rm --platform linux/amd64 --network none -v "$($recipe):/recipe:ro" -v "$($archives):/sources:ro" -v "$($tools):/out" $image bash /recipe/build.sh $Jobs
if ($LASTEXITCODE) { throw 'ffprobe build failed.' }

$exe = Join-Path $tools 'ffprobe.exe'
$version = & $exe -version
if ($LASTEXITCODE -or $version[0] -notmatch '^ffprobe version 9\.1 ' -or
    ($version -match '--enable-(gpl|nonfree|version3|small)')) { throw 'Unexpected ffprobe build.' }
$license = & $exe -hide_banner -L
if ($LASTEXITCODE -or !($license -match 'Lesser General Public License') -or !($license -match 'version 2\.1')) {
    throw 'Expected LGPL 2.1 or later.'
}
$decoders = & $exe -hide_banner -decoders
if ($LASTEXITCODE) { throw 'Cannot list decoders.' }
foreach ($codec in 'libdav1d','hevc','h264','mpeg2video','vp9','dca','eac3','truehd','pgssub','png','mjpeg') {
    if (!($decoders -match "\s$codec\s")) { throw "Missing decoder: $codec" }
}
Copy-Item -LiteralPath "$recipe\NOTICE.txt" -Destination $tools
$version + "SHA256 $((Get-FileHash -LiteralPath $exe).Hash)" |
    Set-Content -LiteralPath "$tools\ffprobe-version.txt" -Encoding utf8NoBOM

# Упаковываем только исходники и рецепт. Установка и автообновление их не скачивают.
$zip = [IO.Compression.ZipFile]::Open("$root\ffprobe-9.1-sources.zip", 'Create')
try {
    foreach ($file in Get-ChildItem -LiteralPath $recipe -File -Recurse | Sort-Object FullName) {
        $name = [IO.Path]::GetRelativePath($recipe, $file.FullName).Replace('\','/')
        $entry = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::NoCompression)
        $entry.LastWriteTime = [DateTimeOffset]'2000-01-01T00:00:00Z'
        $inputFile = $file.OpenRead()
        try {
            $destination = $entry.Open()
            try { $inputFile.CopyTo($destination) } finally { $destination.Dispose() }
        } finally { $inputFile.Dispose() }
    }
} finally { $zip.Dispose() }

$files = @(Get-ChildItem -LiteralPath $tools -Recurse -File) + (Get-Item -LiteralPath "$root\ffprobe-9.1-sources.zip")
$files | Sort-Object FullName | ForEach-Object {
    $name = [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\','/')
    "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $name"
} | Set-Content -LiteralPath "$root\bundle.sha256" -Encoding ascii
Get-Content -LiteralPath "$root\bundle.sha256"
