$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$target = (New-Item -ItemType Directory -Force -Path (Join-Path $root ('.cache/build-' + [Guid]::NewGuid().ToString('N')))).FullName
$cache = (New-Item -ItemType Directory -Force -Path (Join-Path $root '.cache/webview2')).FullName
$version = '1.0.3912.50'
$nuget = Join-Path $cache 'webview2.zip'
if (-not (Test-Path -LiteralPath $nuget)) {
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/microsoft.web.webview2.$version.nupkg" -OutFile $nuget
}
if ((Get-FileHash -LiteralPath $nuget -Algorithm SHA256).Hash -ne '8DD696301D8E5AD8389F26B636329BBF35754B793974E82168B1F6DDA234EB07') {
    throw 'WebView2 SDK checksum mismatch'
}
Expand-Archive -LiteralPath $nuget -DestinationPath $cache -Force
$dlls = @('Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll')
foreach ($file in $dlls) { Copy-Item -LiteralPath (Join-Path $cache "lib/net462/$file") -Destination $target -Force }
Copy-Item -LiteralPath (Join-Path $cache 'runtimes/win-x64/native/WebView2Loader.dll') -Destination $target -Force
Copy-Item -LiteralPath (Join-Path $cache 'LICENSE.txt') -Destination (Join-Path $target 'WebView2-LICENSE.txt') -Force
$icon = Join-Path $src 'qzy-route.ico'
$options = @('/nologo','/target:winexe','/platform:x64','/codepage:65001','/optimize+',
    '/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.Management.dll',
    '/r:System.Web.Extensions.dll','/r:System.Security.dll',"/win32icon:$icon","/resource:$icon,QZy.RouteIcon.ico")
$options += @($dlls | ForEach-Object { '/r:' + (Join-Path $target $_) })
$options += @('Connect.html','Connect.css','Connect.js' | ForEach-Object { '/resource:' + (Join-Path $src $_) + ',QZy.' + $_ })
$sources = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' | ForEach-Object FullName)
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
& $compiler @options ("/out:" + (Join-Path $target 'QZy-Connect.exe')) @sources
if ($LASTEXITCODE -ne 0) { throw 'QZy Connect build failed' }
& (Join-Path $PSScriptRoot 'fetch-xray.ps1') -Platform windows-x64
$coreDir = New-Item -ItemType Directory -Path (Join-Path $target 'core')
foreach ($name in @('xray.exe','LICENSE','LICENSE.txt','geoip.dat','geosite.dat')) {
    $file = Join-Path $root "core/$name"
    if (Test-Path -LiteralPath $file) { Copy-Item -LiteralPath $file -Destination $coreDir.FullName }
}
Copy-Item -LiteralPath (Join-Path $root 'README.md'),(Join-Path $root 'LICENSE'),(Join-Path $root 'SECURITY.md') -Destination $target -Force
$docs = (New-Item -ItemType Directory -Force -Path (Join-Path $target 'docs')).FullName
Copy-Item -LiteralPath (Join-Path $root 'docs/accounts.png'),(Join-Path $root 'docs/build.yml'),(Join-Path $root 'docs/hero-dark.svg'),(Join-Path $root 'docs/hero-light.svg') -Destination $docs -Force
$checks = Join-Path $cache 'RouteChecks.exe'
$testCore = (New-Item -ItemType Directory -Force -Path (Join-Path $cache 'core')).FullName
Copy-Item -LiteralPath (Join-Path $root 'core/xray.exe') -Destination $testCore -Force
$testInputs = @((Join-Path $src 'Profiles.cs'),(Join-Path $src 'Tunnel.cs'),(Join-Path $root 'tests/WindowsRoutes.cs'))
& $compiler /nologo /target:exe /codepage:65001 /r:System.Web.Extensions.dll /r:System.Security.dll "/out:$checks" @testInputs
if ($LASTEXITCODE -ne 0) { throw 'Windows tests did not compile' }
& $checks
if ($LASTEXITCODE -ne 0) { throw 'Windows route tests failed' }
New-Item -ItemType Directory -Force -Path (Join-Path $root 'dist') | Out-Null
Compress-Archive -Path (Join-Path $target '*') -DestinationPath (Join-Path $root 'dist/QZy-Connect-windows-x64.zip') -Force
