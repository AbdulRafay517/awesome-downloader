$ErrorActionPreference = 'Continue'
$alreadyInstalled = -1978335189  # APPINSTALLER_CLI_ERROR_UPDATE_NOT_APPLICABLE
foreach ($id in 'Microsoft.DotNet.SDK.10', 'NSIS.NSIS') {
    winget install --exact --id $id --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne $alreadyInstalled) { exit $LASTEXITCODE }
}
exit 0
