#!/usr/bin/env bash
# Compile the Windows-side collector using the C# compiler that ships with Windows.
#
# No .NET SDK, no NuGet, no Visual Studio: csc.exe has lived in
# C:\Windows\Microsoft.NET\Framework64\v4.0.30319 on every Windows install since
# Vista, so this builds on a clean machine. It is the C# 5 compiler, hence the
# deliberately conservative language level in the sources.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="$HERE/bin"
mkdir -p "$OUT_DIR"

CSC='C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
SOURCES=(Program.cs Json.cs Pdh.cs Nvml.cs Cpu.cs Battery.cs Sensors.cs SysInfo.cs Efficiency.cs AssemblyInfo.cs)

# csc.exe is a Windows binary, so every path it sees must be a Windows path.
win_out="$(wslpath -w "$OUT_DIR/legion-collector.exe")"
win_srcs=()
for s in "${SOURCES[@]}"; do
  win_srcs+=("$(wslpath -w "$HERE/$s")")
done

echo "==> building legion-collector.exe"
powershell.exe -NoProfile -NonInteractive -Command "
  & '$CSC' /nologo /target:exe /platform:x64 /optimize+ /unsafe+ \
     /out:'$win_out' \
     /reference:System.dll \
     /reference:System.Management.dll \
     /reference:System.Web.Extensions.dll \
     $(printf "'%s' " "${win_srcs[@]}")
  exit \$LASTEXITCODE
"

cp -f "$HERE/App.config" "$OUT_DIR/legion-collector.exe.config"

echo "==> built $OUT_DIR/legion-collector.exe"
