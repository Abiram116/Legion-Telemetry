#!/usr/bin/env bash
# Installs legion-stat as a command available from any WSL terminal.
#
# The collector is installed under a CONTENT-HASHED filename. This is not
# decoration — it works around a real WSL interop behaviour: once Windows has
# executed a .exe at a given \\wsl.localhost\... path, it keeps serving that image
# even after the file is replaced. Deleting and re-copying does not invalidate it,
# because the cache is keyed by path rather than by inode or mtime. The symptom is
# vicious: you rebuild, reinstall, and silently keep running the old binary.
#
# Giving each build a distinct filename means a changed collector is always a path
# Windows has never executed, so it always loads fresh. Identical rebuilds reuse
# the same name, which is safe precisely because the bytes match.
set -euo pipefail

PROJECT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BIN_DIR="$HOME/.local/bin"

TUI="$PROJECT_DIR/tui/target/release/legion-stat"
COLLECTOR="$PROJECT_DIR/collector/bin/legion-collector.exe"

if [[ ! -x "$TUI" || ! -f "$COLLECTOR" ]]; then
    echo "Not built yet. Run ./build.sh first." >&2
    exit 1
fi

mkdir -p "$BIN_DIR"

# The TUI is an ELF binary run by Linux directly, so it is unaffected and can be
# replaced in place.
install -m 0755 "$TUI" "$BIN_DIR/legion-stat"

HASH="$(md5sum "$COLLECTOR" | cut -c1-8)"
TARGET="$BIN_DIR/legion-collector-$HASH.exe"

# Drop older builds so the directory does not accumulate one exe per rebuild.
shopt -s nullglob
for old in "$BIN_DIR"/legion-collector-*.exe "$BIN_DIR"/legion-collector.exe; do
    [[ "$old" == "$TARGET" ]] && continue
    rm -f "$old"
done
shopt -u nullglob

install -m 0755 "$COLLECTOR" "$TARGET"

echo "Installed:"
echo "  $BIN_DIR/legion-stat"
echo "  $TARGET"

if [[ ":$PATH:" != *":$BIN_DIR:"* ]]; then
    echo
    echo "NOTE: $BIN_DIR is not on your PATH. Add this to your ~/.zshrc:"
    echo "  export PATH=\"\$HOME/.local/bin:\$PATH\""
fi
