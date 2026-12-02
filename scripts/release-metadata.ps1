param(
    [Parameter(Mandatory)][string]$Setup,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
# electron-updater's latest.yml plus SHA256SUMS.txt for the installer. Runs on Windows PowerShell 5.1 and pwsh.
$path = (Resolve-Path -LiteralPath $Setup).ProviderPath
$bytes = [IO.File]::ReadAllBytes($path)
$name = Split-Path -Leaf $path
$dir = Split-Path -Parent $path
$sha512 = [Convert]::ToBase64String([Security.Cryptography.SHA512]::Create().ComputeHash($bytes))
$sha256 = ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)) -replace '-', '').ToLowerInvariant()
$releaseDate = [DateTime]::UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", [Globalization.CultureInfo]::InvariantCulture)
# releaseDate is quoted so YAML keeps it a string. LF endings and no BOM, as the Node version wrote.
$latest = "version: $Version`nfiles:`n  - url: $name`n    sha512: $sha512`n    size: $($bytes.Length)`npath: $name`nsha512: $sha512`nreleaseDate: '$releaseDate'`n"
$utf8 = New-Object System.Text.UTF8Encoding $false
[IO.File]::WriteAllText((Join-Path $dir 'latest.yml'), $latest, $utf8)
[IO.File]::WriteAllText((Join-Path $dir 'SHA256SUMS.txt'), "$sha256  $name`n", $utf8)
