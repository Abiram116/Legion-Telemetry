#!/usr/bin/env bash
# Build both halves of legion-stat:
#   collector/  a Windows .exe, compiled by the csc.exe that ships with Windows
#   tui/        a Linux binary, compiled by cargo
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "==> collector (C#, via Windows' built-in csc.exe)"
"$HERE/collector/build.sh"
chmod +x "$HERE/collector/bin/legion-collector.exe"

echo
echo "==> tui (Rust)"
if ! command -v cargo >/dev/null 2>&1; then
  # rustup installs here but only exports PATH from the shell profile, which a
  # non-interactive build script does not source.
  if [ -f "$HOME/.cargo/env" ]; then
    # shellcheck disable=SC1091
    . "$HOME/.cargo/env"
  else
    echo "cargo not found. Install Rust: https://rustup.rs" >&2
    exit 1
  fi
fi
cargo build --release --manifest-path "$HERE/tui/Cargo.toml"

echo
echo "Built:"
echo "  $HERE/collector/bin/legion-collector.exe"
echo "  $HERE/tui/target/release/legion-stat"
echo
echo "Run it in place with:  ./tui/target/release/legion-stat"
echo "Or install it with:    ./install.sh"
