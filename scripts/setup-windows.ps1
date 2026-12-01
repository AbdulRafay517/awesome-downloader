$ErrorActionPreference = 'Continue'
$alreadyInstalled = -1978335189  # APPINSTALLER_CLI_ERROR_UPDATE_NOT_APPLICABLE
foreach ($id in 'Microsoft.DotNet.SDK.10', 'NSIS.NSIS') {
    winget install --exact --id $id --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne $alreadyInstalled) { exit $LASTEXITCODE }
}
# NativeAOT (integration\native-host.exe) links with MSVC. Report only; installing VS components stays manual.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$msvc = if (Test-Path $vswhere) { & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath }
if (-not $msvc) {
    Write-Warning "MSVC x64 build tools not found; 'dotnet publish app/AwesomeDownloader.NativeHost' (NativeAOT) will fail. Install with: winget install --id Microsoft.VisualStudio.2022.BuildTools --override `"--passive --wait --add Microsoft.VisualStudio.Component.VC.Tools.x86.x64 --add Microsoft.VisualStudio.Component.Windows11SDK.22621`""
}
exit 0
