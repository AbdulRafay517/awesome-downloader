$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# ffmpeg-static b6.1.1 is the release tag ffmpeg-static@5.3.0 installs; deno is pinned to a stable 2.x release.
# yt-dlp goes to vendor\ next to its committed notices (vendor\LICENSE.txt, vendor\THIRD_PARTY_LICENSES.txt).
$ffmpeg = 'https://github.com/eugeneware/ffmpeg-static/releases/download/b6.1.1'
$deno = 'v2.9.8'
$ytDlp = 'https://github.com/yt-dlp/yt-dlp/releases/download/2026.08.19'
$denoZip = @{ Url = "https://github.com/denoland/deno/releases/download/$deno/deno-x86_64-pc-windows-msvc.zip"; Sha256 = 'cba84b26e0df5ae7f74fc66b86a95b866872a86292ebd84fa1e959927edd93bf' }
$files = @(
  @{ Name = 'ffmpeg.exe'; Url = "$ffmpeg/ffmpeg-win32-x64"; Sha256 = '04e1307997530f9cf2fe35cba2ca7e8875ca91da02f89d6c7243df819c94ad00' },
  @{ Name = 'ffmpeg.LICENSE.txt'; Url = "$ffmpeg/win32-x64.LICENSE"; Sha256 = '8ceb4b9ee5adedde47b31e975c1d90c73ad27b6b165a1dcd80c7c545eb65b903' },
  @{ Name = 'ffmpeg.README.txt'; Url = "$ffmpeg/win32-x64.README"; Sha256 = 'a636a7183c58006351acbaf35303c0ed85c6e1320fd4e80de453ba6157de6311' },
  @{ Name = 'deno.exe'; Zip = $denoZip; Sha256 = '924397800533d3eb0ed0c889b20ad70e18b970d93acd8135bc043f425e528266' },
  @{ Name = 'deno.LICENSE.txt'; Url = "https://raw.githubusercontent.com/denoland/deno/$deno/LICENSE.md"; Sha256 = 'f62497fffecc0852960c8d3e6934b9db86d16396e9b604072e923892cae3a588' },
  @{ Name = 'yt-dlp.exe'; Dir = 'vendor'; Url = "$ytDlp/yt-dlp.exe"; Sha256 = '66674953fe251b89f4d08c5f0e35e0728679bd67ab3d7d05c0562af101dd3e7a' }
)
$root = Split-Path -Parent $PSScriptRoot
$runtime = Join-Path $root 'build\runtime'
New-Item -ItemType Directory -Force $runtime | Out-Null

function Test-Sha256($path, $sha256) { (Test-Path $path) -and ((Get-FileHash -Algorithm SHA256 $path).Hash -eq $sha256.ToUpper()) }

function Save-Verified($url, $sha256, $path) {
  $temp = "$path.download"
  Invoke-WebRequest $url -OutFile $temp
  if (-not (Test-Sha256 $temp $sha256)) { Remove-Item $temp; throw "SHA-256 mismatch for $url" }
  Move-Item -Force $temp $path
}

foreach ($file in $files) {
  $path = Join-Path $(if ($file.Dir) { Join-Path $root $file.Dir } else { $runtime }) $file.Name
  if (Test-Sha256 $path $file.Sha256) { continue }
  if (-not $file.Zip) { Save-Verified $file.Url $file.Sha256 $path; continue }
  $zip = Join-Path $runtime "$($file.Name).zip"
  $unpacked = Join-Path $runtime "$($file.Name).unpacked"
  Save-Verified $file.Zip.Url $file.Zip.Sha256 $zip
  Remove-Item -Recurse -Force $unpacked -ErrorAction SilentlyContinue
  Expand-Archive $zip -DestinationPath $unpacked
  $extracted = Join-Path $unpacked $file.Name
  if (-not (Test-Sha256 $extracted $file.Sha256)) { throw "SHA-256 mismatch for $($file.Name) in $($file.Zip.Url)" }
  Move-Item -Force $extracted $path
  Remove-Item -Recurse -Force $unpacked, $zip
}
