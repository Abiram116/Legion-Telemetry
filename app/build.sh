#!/usr/bin/env bash
# Compile the desktop app with the C# compiler that ships inside Windows.
#
# Same zero-install story as the collector: no .NET SDK, no NuGet, no Visual
# Studio. WinForms works here because System.Windows.Forms.dll and
# System.Drawing.dll live in the Framework directory alongside csc.exe.
#
# /target:winexe (not exe) is what suppresses the console window — with /target:exe
# a console is allocated and flashes up behind the dashboard on every launch.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="$HERE/bin"
mkdir -p "$OUT_DIR"

CSC='C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
SOURCES=(Program.cs Dashboard.cs Feed.cs Render.cs Palette.cs Tray.cs Eased.cs StartupEntry.cs Efficiency.cs FastJson.cs PanelProf.cs AssemblyInfo.cs)
ICON="$HERE/LegionVitals.ico"
MANIFEST="$HERE/LegionVitals.exe.manifest"

# Validate the XML side-files before building. A malformed .config or .manifest
# does not fail the compile -- it fails at LAUNCH, with Windows reporting only
# "side-by-side configuration is incorrect" and no hint as to which file or why.
# (The usual cause is an unescaped "--" inside an XML comment, which is illegal
# and which every hand-written comment here is one typo away from.)
for xml in "$HERE/App.config" "$MANIFEST"; do
  python3 -c "import xml.dom.minidom,sys; xml.dom.minidom.parse(sys.argv[1])" "$xml" \
    || { echo "ERROR: $xml is not well-formed XML" >&2; exit 1; }
done

if [[ ! -f "$ICON" ]]; then
  echo "==> generating icon"
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w "$HERE/make-icon.ps1")"
fi

win_out="$(wslpath -w "$OUT_DIR/LegionVitals.exe")"
win_icon="$(wslpath -w "$ICON")"
# Embedded rather than shipped alongside: an external <exe>.manifest is easy to
# lose in a copy, and Windows silently falls back to system DPI awareness if it
# goes missing -- which is exactly the blurry-on-the-laptop-panel bug.
win_manifest="$(wslpath -w "$MANIFEST")"
win_srcs=()
for s in "${SOURCES[@]}"; do
  win_srcs+=("$(wslpath -w "$HERE/$s")")
done

echo "==> building LegionVitals.exe"
powershell.exe -NoProfile -NonInteractive -Command "
  & '$CSC' /nologo /target:winexe /platform:x64 /optimize+ \
     /out:'$win_out' \
     /win32icon:'$win_icon' \
     /win32manifest:'$win_manifest' \
     /reference:System.dll \
     /reference:System.Drawing.dll \
     /reference:System.Windows.Forms.dll \
     /reference:System.Web.Extensions.dll \
     $(printf "'%s' " "${win_srcs[@]}")
  exit \$LASTEXITCODE
"

chmod +x "$OUT_DIR/LegionVitals.exe"

# The CLR reads <exe>.config beside the binary; it carries the GC settings.
cp -f "$HERE/App.config" "$OUT_DIR/LegionVitals.exe.config"

# The app runs the collector as a child process, and looks for it beside itself.
COLLECTOR="$HERE/../collector/bin/legion-collector.exe"
if [[ -f "$COLLECTOR" ]]; then
  cp -f "$COLLECTOR" "$OUT_DIR/legion-collector.exe"
  chmod +x "$OUT_DIR/legion-collector.exe"
  # Its GC settings live beside it and must travel with it.
  cp -f "$COLLECTOR.config" "$OUT_DIR/legion-collector.exe.config" 2>/dev/null || true
else
  echo "NOTE: collector not built yet; run ../collector/build.sh then re-run this." >&2
fi

echo "==> built $OUT_DIR/LegionVitals.exe"
ls -la "$OUT_DIR"
