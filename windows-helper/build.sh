#!/usr/bin/env bash
# Compile LegionHelper.exe with the C# compiler that ships inside Windows.
# setup-helper.ps1 (run once, elevated) installs it; see LegionHelper.cs.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mkdir -p "$HERE/bin"
CSC='C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
powershell.exe -NoProfile -NonInteractive -Command "
  & '$CSC' /nologo /target:winexe /platform:x64 /optimize+ \
     /out:'$(wslpath -w "$HERE/bin/LegionHelper.exe")' \
     /reference:System.Management.dll \
     '$(wslpath -w "$HERE/LegionHelper.cs")'
  exit \$LASTEXITCODE
"
chmod +x "$HERE/bin/LegionHelper.exe"
echo "==> built $HERE/bin/LegionHelper.exe"
