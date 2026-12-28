#!/usr/bin/env bash
# The shell wrapper protocol (AC-N2, AC-N5):
#   - `arb go` with no argument opens the interactive picker through the wrapper and the
#     shell cds to the pick: the wrapper keeps the terminal attached to arb and reads the
#     result from ARB_RESULT_FILE instead of capturing stdout (capturing stdout disables
#     interactive views)
#   - `arb cd` with no argument does the same through `arb path`
#   - `arb go <grove>` stays non-interactive; `arb go -` still toggles
#   - a caller's own command substitution stays non-interactive (strict rule, AC-A1)
#   - arb doctor warns when an installed integration predates the protocol
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi

TMP="$(mktemp -d /tmp/opencode/arb-shell.XXXXXX)"
trap '[[ -n "${KEEP_OUT:-}" ]] || rm -rf "$TMP"' EXIT
export HOME="$TMP/home"
export ARBORIST_HOME="$TMP/config"
# Keep arb's optional herdr integration inert in these suites (AC-H8): the named
# session never has a server, so auto mode silently skips every herdr call.
export HERDR_SESSION="${HERDR_SESSION:-arb-ac-off}"
export FOREST="$TMP/forest"
mkdir -p "$HOME" "$ARBORIST_HOME" "$TMP/src" "$TMP/remotes" "$TMP/bin"
cat > "$ARBORIST_HOME/config.toml" <<EOF
schema_version = 1

[forest]
root = "$FOREST"

[groves]
folder_slug = false
branch_pattern = "{key}"
stale_days = 30
EOF
ln -s "$(command -v git)" "$TMP/bin/git"
ln -s "$ARB" "$TMP/bin/arb"
export PATH="$TMP/bin:$PATH"

PASS=0
pass() { PASS=$((PASS + 1)); echo "PASS $*"; }
fail() { echo "FAIL $*" >&2; exit 1; }
assert_contains() { [[ "$1" == *"$2"* ]] || fail "$3: expected to contain '$2', got: $1"; }
assert_not_contains() { [[ "$1" != *"$2"* ]] || fail "$3: expected NOT to contain '$2'"; }

make_repo() {
  git init -q -b main "$TMP/remotes/$1.git" --bare
  git clone -q "$TMP/remotes/$1.git" "$TMP/src/$1"
  git -C "$TMP/src/$1" config user.name test
  git -C "$TMP/src/$1" config user.email test@example.com
  echo "$1" > "$TMP/src/$1/README.md"
  git -C "$TMP/src/$1" add README.md
  git -C "$TMP/src/$1" commit -qm "init $1"
  git -C "$TMP/src/$1" push -q -u origin main
  git -C "$TMP/src/$1" remote set-head origin -a
}

run_pty() {
  local keys="$1"
  shift
  rm -f "$TMP/fifo"
  mkfifo "$TMP/fifo"
  (
    timeout 25 script -qec "stty cols 100 rows 30 2>/dev/null; $*" /dev/null < "$TMP/fifo" > "$TMP/out" 2>&1
    echo $? > "$TMP/code"
  ) &
  local watcher=$!
  exec 3>"$TMP/fifo"
  sleep 1.5
  local rest="$keys" chunk
  while [[ -n "$rest" ]]; do
    chunk="${rest%%|*}"
    if [[ "$rest" == *"|"* ]]; then
      rest="${rest#*|}"
    else
      rest=""
    fi
    printf '%b' "$chunk" >&3
    sleep 0.6
  done
  sleep 1.2
  exec 3>&-
  wait "$watcher"
  local code
  code="$(cat "$TMP/code")"
  return "$code"
}

make_repo repo-a
arb forest add "$TMP/src/repo-a" --json >/dev/null
arb new g1 --repos repo-a --json >/dev/null
arb new g2 --repos repo-a --json >/dev/null

# `arb go` with no argument through the wrapper: the picker renders and the shell cds.
set +e
run_pty '\r' "bash -c 'eval \"\$(arb init bash)\"; arb go; echo WRAPPED-PWD:\$PWD'"
code=$?
set -e
[[ $code -eq 0 ]] || fail "wrapper go exit code $code"
out="$(cat "$TMP/out")"
assert_contains "$out" "Select a grove" "wrapper go opened the picker (AC-N2)"
assert_contains "$out" "WRAPPED-PWD:$FOREST/g1" "wrapper go cd'ed to the picked grove"
pass "arb go with no argument opens the picker through the wrapper and the shell cds"

# `arb cd` with no argument: the same picker through `arb path`.
set +e
run_pty '\r' "bash -c 'eval \"\$(arb init bash)\"; arb cd; echo CD-PWD:\$PWD'"
code=$?
set -e
[[ $code -eq 0 ]] || fail "wrapper cd exit code $code"
out="$(cat "$TMP/out")"
assert_contains "$out" "Select a grove" "wrapper cd opened the picker (AC-N2)"
assert_contains "$out" "CD-PWD:$FOREST/g1" "wrapper cd cd'ed to the picked grove"
pass "arb cd with no argument opens the picker through the wrapper"

# `arb go <grove>` stays non-interactive.
set +e
run_pty '' "bash -c 'eval \"\$(arb init bash)\"; arb go g2; echo DIRECT-PWD:\$PWD'"
code=$?
set -e
[[ $code -eq 0 ]] || fail "wrapper direct go exit code $code"
out="$(cat "$TMP/out")"
assert_not_contains "$out" "Select a grove" "explicit grove must not open the picker"
assert_contains "$out" "DIRECT-PWD:$FOREST/g2" "wrapper direct go cd'ed"
pass "arb go <grove> through the wrapper cd's without a picker"

# `arb go -` still toggles to the previously used grove (AC-N3).
set +e
run_pty '' "bash -c 'eval \"\$(arb init bash)\"; arb go g1 >/dev/null; arb go g2 >/dev/null; arb go -; echo TOGGLE-PWD:\$PWD'"
code=$?
set -e
[[ $code -eq 0 ]] || fail "wrapper toggle exit code $code"
assert_contains "$(cat "$TMP/out")" "TOGGLE-PWD:$FOREST/g1" "arb go - toggled back"
pass "arb go - toggles to the previous grove through the wrapper (AC-N3)"

# A caller's own command substitution stays non-interactive (AC-A1).
set +e
run_pty '' "bash -c 'eval \"\$(arb init bash)\"; out=\$(arb go); echo CAPTURE-EXIT:\$? OUT:[\$out]'"
code=$?
set -e
[[ $code -eq 0 ]] || fail "capture exit code $code"
out="$(cat "$TMP/out")"
assert_not_contains "$out" "Select a grove" "captured stdout must not open the picker"
assert_contains "$out" "CAPTURE-EXIT:2 OUT:[]" "captured go fails cleanly with the usage error"
pass "captured stdout keeps arb go non-interactive with a clean usage error (AC-A1)"

# arb doctor warns on an integration that predates the result-file protocol.
mkdir -p "$HOME"
cat > "$HOME/.bashrc" <<'EOF'
# arborist shell integration for bash (arb init bash)
arb() {
    if [ "$1" = "go" ]; then
        local __arb_dir
        __arb_dir="$(command arb go "${@:2}")" || return $?
        builtin cd "$__arb_dir" || return $?
    else
        command arb "$@"
    fi
}
EOF
assert_contains "$(arb doctor 2>&1)" "older arb" "doctor warns on a stale integration"
arb init bash >> "$HOME/.bashrc"
assert_not_contains "$(arb doctor 2>&1)" "older arb" "doctor accepts the current integration"
assert_not_contains "$(arb doctor 2>&1)" "Shell integration for bash was not found" "doctor finds the installed integration"
pass "arb doctor detects a stale (pre-ARB_RESULT_FILE) shell integration"

echo "ALL SHELL CHECKS PASSED ($PASS)"
