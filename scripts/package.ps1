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
Invoke-Checked powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-node.ps1
Copy-Item (Join-Path $runtime 'node.exe') (Join-Path $staging 'runtime')

foreach ($dir in 'core', 'sidecar', 'desktop', 'integration', 'extension') { Copy-Item -Recurse $dir $app }
Copy-Item package.json, package-lock.json $app
# Tests, the dead Electron entry points and locally generated browser-integration files stay out.
Get-ChildItem $app -Recurse -File -Include *.test.cjs, *.test.mjs | Remove-Item
Get-ChildItem $app -Recurse -Directory -Filter tests | Remove-Item -Recurse
Remove-Item (Join-Path $app 'desktop\main.cjs'), (Join-Path $app 'desktop\preload.cjs')
foreach ($generated in 'native-host.exe', 'native-host.cmd', 'desktop-launch.json', 'runtime-path.txt') {
    Remove-Item (Join-Path $app "integration\$generated") -ErrorAction SilentlyContinue
}
if (Test-Path vendor\yt-dlp.exe) {
    New-Item -ItemType Directory (Join-Path $app 'vendor') | Out-Null
    Copy-Item vendor\yt-dlp.exe, vendor\*.txt (Join-Path $app 'vendor')
} else {
    Write-Warning "vendor\yt-dlp.exe not found $([char]0x2014) the legacy watch-URL resolver will be unavailable in this build."  # ASCII source: PS 5.1 reads BOM-less UTF-8 as ANSI
}

# The bundled runtime's npm on Windows, so ffmpeg-static's install script fetches the win32 ffmpeg.exe.
$env:Path = "$runtime;$env:Path"
$env:npm_config_cache = Join-Path $runtime 'npm-cache'
Push-Location $app
try { Invoke-Checked (Join-Path $runtime 'npm.cmd') ci --omit=dev --no-audit --no-fund }
finally { Pop-Location }

# Same license files as package.json build.extraResources.
$licenses = Join-Path $staging 'licenses'
$modules = Join-Path $app 'node_modules'
Copy-Item (Join-Path $modules 'ffmpeg-static\ffmpeg.exe.LICENSE') (Join-Path $licenses 'FFmpeg-LICENSE.txt')
Copy-Item (Join-Path $modules 'ffmpeg-static\ffmpeg.exe.README') (Join-Path $licenses 'FFmpeg-BUILD.txt')
Copy-Item (Join-Path $modules 'ffmpeg-static\LICENSE') (Join-Path $licenses 'ffmpeg-static-LICENSE.txt')
Copy-Item (Join-Path $modules 'googlevideo\LICENSE') (Join-Path $licenses 'googlevideo-LICENSE.txt')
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
Invoke-Checked (Join-Path $runtime 'node.exe') scripts/release-metadata.mjs $setup $Version
Get-ChildItem $release | Format-Table Name, Length
