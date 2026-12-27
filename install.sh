#!/usr/bin/env bash
#
# Arborist (arb) installer — Linux and macOS.
#
# Latest release, default location (~/.local/bin):
#   curl -fsSL https://raw.githubusercontent.com/brian-guerrero/arborist/main/install.sh | bash
#
# Options (pass after `bash -s --`):
#   curl -fsSL https://raw.githubusercontent.com/.../install.sh | bash -s -- --version v0.0.1 --bin /usr/local/bin
#
# Windows: download arb-win-x64.zip from the releases page and extract arb.exe.

set -euo pipefail

REPO="brian-guerrero/arborist"
BASE_URL="https://github.com/${REPO}/releases"
RAW_URL="https://raw.githubusercontent.com/${REPO}/main/install.sh"

VERSION="latest"
BIN_DIR="${XDG_BIN_HOME:-${HOME}/.local/bin}"

say() { printf '%s\n' "$*"; }
err() { printf 'install: %s\n' "$*" >&2; }
die() { err "$*"; exit 1; }

usage() {
  cat <<EOF
install.sh — install the Arborist (arb) CLI from GitHub releases

usage: install.sh [--bin <dir>] [--version <tag>] [-h | --help]

options:
  --bin <dir>      install directory (default: \$XDG_BIN_HOME or ~/.local/bin)
  --version <tag>  release tag to install, e.g. v0.0.1 (default: latest)
  -h, --help       show this help

examples:
  curl -fsSL ${RAW_URL} | bash
  curl -fsSL ${RAW_URL} | bash -s -- --version v0.0.1
  curl -fsSL ${RAW_URL} | sudo bash -s -- --bin /usr/local/bin
EOF
}

# --- arguments -----------------------------------------------------------------

while [ $# -gt 0 ]; do
  case "$1" in
    --bin)
      [ $# -ge 2 ] || die "--bin requires a directory"
      BIN_DIR="$2"; shift 2 ;;
    --version)
      [ $# -ge 2 ] || die "--version requires a tag, e.g. v0.0.1"
      VERSION="$2"; shift 2 ;;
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
    die "this script does not run under Windows shells. Download arb-win-x64.zip from ${BASE_URL} and extract arb.exe." ;;
  *)
    die "unsupported operating system: ${os}" ;;
esac

case "$arch" in
  x86_64|amd64)  rid_arch="x64" ;;
  aarch64|arm64) rid_arch="arm64" ;;
  *)
    die "unsupported architecture: ${arch} (prebuilt binaries exist for x64 and arm64)" ;;
esac

rid="${rid_os}-${rid_arch}"
asset="arb-${rid}.tar.gz"

if [ "$VERSION" = "latest" ]; then
  url="${BASE_URL}/latest/download/${asset}"
else
  case "$VERSION" in v*) ;; *) VERSION="v${VERSION}" ;; esac
  url="${BASE_URL}/download/${VERSION}/${asset}"
fi

# --- download ------------------------------------------------------------------

if command -v curl >/dev/null 2>&1; then
  fetch() { curl -fsSL --retry 3 --connect-timeout 15 -o "$1" "$2"; }
elif command -v wget >/dev/null 2>&1; then
  fetch() { wget -q --timeout=30 -O "$1" "$2"; }
else
  die "need curl or wget to download ${asset}"
fi

tmp="$(mktemp -d "${TMPDIR:-/tmp}/arb-install.XXXXXX")"
trap 'rm -rf "$tmp"' EXIT

say "Downloading ${asset} (${VERSION})"
fetch "$tmp/$asset" "$url" \
  || die "download failed: $url (does release ${VERSION} exist? check ${BASE_URL})"
[ -s "$tmp/$asset" ] || die "downloaded file is empty: $url"
tar -tzf "$tmp/$asset" >/dev/null 2>&1 \
  || die "downloaded archive is corrupt; try again"

tar -xzf "$tmp/$asset" -C "$tmp"

# Release archives hold a single binary named arb-<rid> (or arb).
src=""
for candidate in "$tmp/arb" "$tmp/arb-$rid"; do
  if [ -f "$candidate" ]; then
    src="$candidate"
    break
  fi
done
[ -n "$src" ] || die "no arb binary found inside ${asset}"

# --- install -------------------------------------------------------------------

if ! mkdir -p "$BIN_DIR" 2>/dev/null; then
  die "cannot create ${BIN_DIR} — pick another directory with --bin, or rerun with sudo"
fi
[ -w "$BIN_DIR" ] || die "${BIN_DIR} is not writable — pick another directory with --bin, or rerun with sudo"

# Stage inside the temp dir, then rename into place so a failed copy never
# leaves a half-written binary behind.
cp "$src" "$tmp/arb.staged"
chmod 755 "$tmp/arb.staged"
dest="$BIN_DIR/arb"
mv -f "$tmp/arb.staged" "$dest"

# --- verify --------------------------------------------------------------------

"$dest" --help >/dev/null 2>&1 \
  || die "installed binary failed to start (your OS may be too old for the prebuilt build — see the README to build from source)"

# --- next steps ----------------------------------------------------------------

say ""
say "Installed arb to ${dest}"

case ":$PATH:" in
  *":$BIN_DIR:"*) ;;
  *)
    say ""
    say "NOTE: ${BIN_DIR} is not on this shell's PATH. Add it, then restart the shell:"
    case "${SHELL:-}" in
      */fish) say "    fish_add_path ${BIN_DIR}" ;;
      */zsh)  say "    echo 'export PATH=\"${BIN_DIR}:\$PATH\"' >> ~/.zshrc" ;;
      *)      say "    echo 'export PATH=\"${BIN_DIR}:\$PATH\"' >> ~/.bashrc" ;;
    esac
    ;;
esac

if command -v git >/dev/null 2>&1; then
  :
else
  say ""
  say "NOTE: git was not found on PATH — arb needs git 2.30+ to manage worktrees."
fi

shell_name="$(basename "${SHELL:-}")"
case "$shell_name" in
  bash|zsh)  init_shell="$shell_name" ;;
  fish)      init_shell="fish" ;;
  pwsh|powershell) init_shell="pwsh" ;;
  *)         init_shell="" ;;
esac

say ""
say "Next steps:"
say "  1. Verify your setup:  arb doctor"
if [ -n "$init_shell" ]; then
  say "  2. Shell integration (enables 'arb go <grove>' and tab completion):"
  case "$init_shell" in
    bash|zsh) say "       echo 'eval \"\$(arb init ${init_shell})\"' >> ~/.${init_shell}rc" ;;
    fish)     say "       echo 'arb init fish | source' >> ~/.config/fish/config.fish" ;;
    pwsh)     say "       Add-Content \$PROFILE 'arb init pwsh | Out-String | Invoke-Expression'" ;;
  esac
  say "  3. Register a repo:    arb forest add ~/src/my-repo"
else
  say "  2. Shell integration:  arb init bash|zsh|fish|pwsh"
  say "  3. Register a repo:    arb forest add ~/src/my-repo"
fi
