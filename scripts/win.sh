#!/usr/bin/env bash
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
profile="$(cd /mnt/c && cmd.exe /c 'echo %USERPROFILE%' 2>/dev/null | tr -d '\r')"
win_root="${WIN_ROOT:-$profile\\dev\\awesome-downloader}"
mirror="$(wslpath -u "$win_root")"
mkdir -p "$mirror"
rsync -a --delete \
  --exclude .git/ --exclude node_modules/ --exclude bin/ --exclude obj/ \
  --exclude build/runtime/ --exclude /vendor/yt-dlp.exe --exclude staging/ --exclude release/ \
  "$repo/" "$mirror/"
cd /mnt/c
exec powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Set-Location '$win_root'; $*; exit \$LASTEXITCODE"
