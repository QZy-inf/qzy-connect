param(
    [ValidateSet('windows-x64','macos-x64','macos-arm64')]
    [Parameter(Mandatory)][string]$Platform
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$release = 'v26.10.21'
$archives = @{
    'windows-x64' = @('Xray-windows-64.zip','fc58c39ee2f2717b4c54d28d374362389e5319b20ae44aea76ea45a5243ec827')
    'macos-x64' = @('Xray-macos-64.zip','8e5169b429e76ce5f550c8294db465bc259f30c158ba900aa40802b76ad2f66e')
    'macos-arm64' = @('Xray-macos-arm64-v8a.zip','926cc55fda2a8757dabe4f22dc98772f218ace025f101bd0b68aee232e59d5dc')
}
$archiveName,$hash = $archives[$Platform]
$cache = (New-Item -ItemType Directory -Force -Path (Join-Path $root ".cache/$Platform")).FullName
$archive = Join-Path $cache $archiveName
if (-not (Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest "https://github.com/XTLS/Xray-core/releases/download/$release/$archiveName" -OutFile $archive
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $hash) { throw 'Xray checksum mismatch' }
$expanded = Join-Path $cache 'xray'
Expand-Archive -LiteralPath $archive -DestinationPath $expanded -Force
$core = (New-Item -ItemType Directory -Force -Path (Join-Path $root 'core')).FullName
$binary = if ($Platform -eq 'windows-x64') { 'xray.exe' } else { 'xray' }
Copy-Item -LiteralPath (Join-Path $expanded $binary) -Destination $core -Force
foreach ($name in @('LICENSE','LICENSE.txt','geoip.dat','geosite.dat')) {
    $from = Join-Path $expanded $name
    if (Test-Path -LiteralPath $from) { Copy-Item -LiteralPath $from -Destination $core -Force }
}
if ($Platform -like 'macos-*') { & chmod +x (Join-Path $core $binary) }
