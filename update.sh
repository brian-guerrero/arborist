#!/usr/bin/env bash
#
# Arborist (arb) updater — installs the published binary from this checkout over the
# arb on PATH, in the same default location as install.sh.
#
#   ./update.sh             install bin/Release/.../publish/arb → ~/.local/bin/arb
#   ./update.sh --build     publish (Native AOT) first, then install
#   ./update.sh --bin <dir> install somewhere else (default: $XDG_BIN_HOME or ~/.local/bin)
#
# Run `dotnet publish` (or --build) whenever the code changed; update itself is instant.

set -euo pipefail

BIN_DIR="${XDG_BIN_HOME:-${HOME}/.local/bin}"
BUILD=0

say() { printf '%s\n' "$*"; }
err() { printf 'update: %s\n' "$*" >&2; }
die() { err "$*"; exit 1; }

usage() {
  cat <<EOF
update.sh — install the published Arborist (arb) binary from this checkout

usage: update.sh [--bin <dir>] [--build] [-h | --help]

options:
  --bin <dir>   install directory (default: \$XDG_BIN_HOME or ~/.local/bin)
  --build       run dotnet publish first (Native AOT, this platform)
  -h, --help    show this help

examples:
  dotnet publish src/Arborist.CLI/Arborist.CLI.csproj -c Release -r linux-x64
  ./update.sh
  ./update.sh --build
  sudo ./update.sh --bin /usr/local/bin
EOF
}

# --- arguments -----------------------------------------------------------------

while [ $# -gt 0 ]; do
  case "$1" in
    --bin)
      [ $# -ge 2 ] || die "--bin requires a directory"
      BIN_DIR="$2"; shift 2 ;;
    --build)
      BUILD=1; shift ;;
    -h|--help)
      usage; exit 0 ;;
    *)
      die "unknown option: $1 (see --help)" ;;
  esac
done

# Expand ~ and make relative paths absolute so messages and PATH checks are correct.
case "$BIN_DIR" in
  '~')      BIN_DIR="$HOME" ;;
  '~'/*)    BIN_DIR="${HOME}${BIN_DIR#\~}" ;;
esac
case "$BIN_DIR" in
  /*) ;;
  *)  BIN_DIR="$PWD/$BIN_DIR" ;;
esac

# --- platform ------------------------------------------------------------------

os="$(uname -s)"
arch="$(uname -m)"

case "$os" in
  Linux)    rid_os="linux" ;;
  Darwin)   rid_os="osx" ;;
  MINGW*|MSYS*|CYGWIN*)
    die "this script does not run under Windows shells. Build with dotnet publish (see the README) and copy arb.exe to a directory on PATH." ;;
  *)
    die "unsupported operating system: ${os}" ;;
esac

case "$arch" in
  x86_64|amd64)  rid_arch="x64" ;;
  aarch64|arm64) rid_arch="arm64" ;;
  *)
    die "unsupported architecture: ${arch}" ;;
esac

rid="${rid_os}-${rid_arch}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BINARY="$ROOT/src/Arborist.CLI/bin/Release/net11.0/$rid/publish/arb"

# --- publish (only with --build) ------------------------------------------------

if [ "$BUILD" -eq 1 ]; then
  command -v dotnet >/dev/null 2>&1 \
    || die "dotnet was not found — the SDK is pinned by global.json (11.0.101); see the README to install it"
  say "Publishing Native AOT (${rid})…"
  dotnet publish "$ROOT/src/Arborist.CLI/Arborist.CLI.csproj" -c Release -r "$rid"
fi

[ -x "$BINARY" ] \
  || die "no published binary at ${BINARY} — run 'dotnet publish src/Arborist.CLI/Arborist.CLI.csproj -c Release -r ${rid}' first, or use --build"

# --- install -------------------------------------------------------------------

if ! mkdir -p "$BIN_DIR" 2>/dev/null; then
  die "cannot create ${BIN_DIR} — pick another directory with --bin, or rerun with sudo"
fi
[ -w "$BIN_DIR" ] || die "${BIN_DIR} is not writable — pick another directory with --bin, or rerun with sudo"

# Stage inside the destination directory, then rename into place, so the swap is
# atomic and a failed copy never leaves a half-written binary behind.
staged="$BIN_DIR/.arb.staged.$$"
trap 'rm -f "$staged"' EXIT
cp "$BINARY" "$staged"
chmod 755 "$staged"

dest="$BIN_DIR/arb"
mv -f "$staged" "$dest"
trap - EXIT

"$dest" --help >/dev/null 2>&1 \
  || die "installed binary failed to start — run '${dest} doctor' for details"

say "Updated ${dest}  (from ${BINARY})"

case ":$PATH:" in
  *":$BIN_DIR:"*) ;;
  *)
    say ""
    say "NOTE: ${BIN_DIR} is not on this shell's PATH."
    ;;
esac
