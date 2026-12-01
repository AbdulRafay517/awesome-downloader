param([string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (-not $Version) { $Version = (Get-Content package.json -Raw | ConvertFrom-Json).version }
$staging = Join-Path $root 'staging'
$release = Join-Path $root 'release'
$runtime = Join-Path $root 'build\runtime'
$app = Join-Path $staging 'app'

function Invoke-Checked([string]$exe) {
    & $exe @args
    if ($LASTEXITCODE -ne 0) { throw "$exe exited with $LASTEXITCODE" }
}

Remove-Item -Recurse -Force $staging, $release -ErrorAction SilentlyContinue
New-Item -ItemType Directory $staging, $release, $app, (Join-Path $staging 'runtime'), (Join-Path $staging 'licenses') | Out-Null

Invoke-Checked dotnet publish app/AwesomeDownloader/AwesomeDownloader.csproj -c Release -r win-x64 "-p:Version=$Version" -o $staging
Invoke-Checked powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-tools.ps1
foreach ($tool in 'ffmpeg.exe', 'deno.exe') { Copy-Item (Join-Path $runtime $tool) (Join-Path $staging 'runtime') }

# Only native-host.exe ships from integration\; the register/package scripts and README are developer tools.
Invoke-Checked dotnet publish app/AwesomeDownloader.NativeHost -c Release -o (Join-Path $app 'integration')
Copy-Item -Recurse extension $app
Get-ChildItem (Join-Path $app 'extension') -Recurse -File -Include *.test.cjs, *.test.mjs | Remove-Item
if (Test-Path vendor\yt-dlp.exe) {
    New-Item -ItemType Directory (Join-Path $app 'vendor') | Out-Null
    Copy-Item vendor\yt-dlp.exe, vendor\*.txt (Join-Path $app 'vendor')
} else {
    Write-Warning "vendor\yt-dlp.exe not found $([char]0x2014) the legacy watch-URL resolver will be unavailable in this build."  # ASCII source: PS 5.1 reads BOM-less UTF-8 as ANSI
}

# Licenses of the bundled media tools.
$licenses = Join-Path $staging 'licenses'
Copy-Item (Join-Path $runtime 'ffmpeg.LICENSE.txt') (Join-Path $licenses 'FFmpeg-LICENSE.txt')
Copy-Item (Join-Path $runtime 'ffmpeg.README.txt') (Join-Path $licenses 'FFmpeg-BUILD.txt')
Copy-Item (Join-Path $runtime 'deno.LICENSE.txt') (Join-Path $licenses 'Deno-LICENSE.txt')
# Notices for the bundled runtimes and libraries; Copy-Item throws if one is missing.
# H.NotifyIcon's NuGet package carries only an MIT expression, so its LICENSE.md (v2.4.1) is kept in build\licenses.
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$deps = Get-Content (Join-Path $staging 'AwesomeDownloader.deps.json') -Raw | ConvertFrom-Json
$dotnetPack = $deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/*' }
if (-not $dotnetPack) { throw 'The .NET runtime pack is not listed in AwesomeDownloader.deps.json.' }
$dotnet = Join-Path $nuget ($dotnetPack -replace '^runtimepack\.', '').ToLowerInvariant()
$appSdkVersion = ([xml](Get-Content app\AwesomeDownloader\AwesomeDownloader.csproj -Raw)).Project.ItemGroup.PackageReference |
    Where-Object { $_.Include -eq 'Microsoft.WindowsAppSDK' } | ForEach-Object { $_.Version }
$appSdk = Join-Path $nuget "microsoft.windowsappsdk\$appSdkVersion"
Copy-Item (Join-Path $dotnet 'LICENSE.TXT') (Join-Path $licenses 'dotnet-runtime-LICENSE.txt')
Copy-Item (Join-Path $dotnet 'THIRD-PARTY-NOTICES.TXT') (Join-Path $licenses 'dotnet-runtime-THIRD-PARTY-NOTICES.txt')
Copy-Item (Join-Path $appSdk 'license.txt') (Join-Path $licenses 'WindowsAppSDK-LICENSE.txt')
Copy-Item (Join-Path $appSdk 'NOTICE.txt') (Join-Path $licenses 'WindowsAppSDK-NOTICE.txt')
Copy-Item build\licenses\H.NotifyIcon-LICENSE.txt $licenses
Copy-Item THIRD-PARTY.md, LICENSE $staging

$makensis = @(
    $(if ($env:NSIS_HOME) { Join-Path $env:NSIS_HOME 'makensis.exe' }),
    (Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'),
    (Join-Path $env:ProgramFiles 'NSIS\makensis.exe'),
    (Get-Command makensis.exe -ErrorAction SilentlyContinue).Source
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $makensis) { throw 'makensis.exe not found; run scripts/setup-windows.ps1' }
$setup = Join-Path $release 'Awesome-Downloader-Setup.exe'
Invoke-Checked $makensis /V2 /WX "/DVERSION=$Version" "/DSTAGING_DIR=$staging" "/DOUTPUT_FILE=$setup" build\installer.nsi
if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw 'node not found on PATH (needed for release metadata)' }
Invoke-Checked node scripts/release-metadata.mjs $setup $Version
Get-ChildItem $release | Format-Table Name, Length
