$ErrorActionPreference = 'Stop'
$version = '22.23.5'
$sha256 = '4a191082e9706866830379d577d2cc8a50c776fcd9436a8d061b063ed0d9a0e3'
$root = Split-Path -Parent $PSScriptRoot
$runtime = Join-Path $root 'build\runtime'
$zip = Join-Path $root 'build\runtime.zip'
$node = Join-Path $runtime 'node.exe'
if ((Test-Path $node) -and ((& $node --version) -eq "v$version")) { exit 0 }
New-Item -ItemType Directory -Force (Join-Path $root 'build') | Out-Null
$name = "node-v$version-win-x64"
Invoke-WebRequest "https://nodejs.org/dist/v$version/$name.zip" -OutFile $zip
if ((Get-FileHash -Algorithm SHA256 $zip).Hash -ne $sha256.ToUpper()) { [Console]::Error.WriteLine('node zip SHA-256 mismatch'); exit 1 }
Remove-Item -Recurse -Force $runtime -ErrorAction SilentlyContinue
Expand-Archive $zip -DestinationPath (Join-Path $root 'build')
Move-Item (Join-Path $root "build\$name") $runtime
Remove-Item $zip
