#!/usr/bin/env bash
# The interactive status dashboard (the CLI table's "interactive on a TTY" for arb status,
# plus the dashboard decisions):
#   - `arb status` on a TTY opens the dashboard: grove and tree rows, actions, clean quit
#   - navigation selects rows; c copies the selected path (AC-Q9's copy-path action)
#   - o opens the selected grove (generates the workspace file), s syncs it
#   - p hands the terminal to the prune review and comes back to a refreshed dashboard
#   - `arb status <grove>` filters to that grove; --json on a TTY still prints one JSON document
#   - --watch auto-refreshes; q quits promptly with the terminal restored
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi

TMP="$(mktemp -d /tmp/opencode/arb-dashboard.XXXXXX)"
trap '[[ -n "${KEEP_OUT:-}" ]] || rm -rf "$TMP"' EXIT
export HOME="$TMP/home"
export ARBORIST_HOME="$TMP/config"
# Keep arb's optional herdr integration inert in these suites (AC-H8): the named
# session never has a server, so auto mode silently skips every herdr call.
export HERDR_SESSION="${HERDR_SESSION:-arb-ac-off}"
export FOREST="$TMP/forest"
mkdir -p "$HOME" "$ARBORIST_HOME" "$TMP/src" "$TMP/remotes"
cat > "$ARBORIST_HOME/config.toml" <<EOF
schema_version = 1

[forest]
root = "$FOREST"

[groves]
folder_slug = false
branch_pattern = "{key}"
stale_days = 30
EOF

PASS=0
pass() { PASS=$((PASS + 1)); echo "PASS $*"; }
fail() { echo "FAIL $*" >&2; exit 1; }
assert_eq() { [[ "$1" == "$2" ]] || fail "$3: expected '$2', got '$1'"; }
assert_contains() { [[ "$1" == *"$2"* ]] || fail "$3: expected to contain '$2', got: $1"; }
assert_not_contains() { [[ "$1" != *"$2"* ]] || fail "$3: expected NOT to contain '$2'"; }

make_repo() {
  local name="$1"
  git init -q -b main "$TMP/remotes/$name.git" --bare
  git clone -q "$TMP/remotes/$name.git" "$TMP/src/$name"
  git -C "$TMP/src/$name" config user.name test
  git -C "$TMP/src/$name" config user.email test@example.com
  echo "$name" > "$TMP/src/$name/README.md"
  git -C "$TMP/src/$name" add README.md
  git -C "$TMP/src/$name" commit -qm "init $name"
  git -C "$TMP/src/$name" push -q -u origin main
  git -C "$TMP/src/$name" remote set-head origin -a
}

# Run arb under a pty with a fixed size, feeding keystrokes after the app has started.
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
  sleep 0.9
  exec 3>&-
  wait "$watcher"
  local code
  code="$(cat "$TMP/code")"
  return "$code"
}

make_repo repo-a
make_repo repo-b
"$ARB" forest add "$TMP/src/repo-a" --json >/dev/null
"$ARB" forest add "$TMP/src/repo-b" --json >/dev/null
"$ARB" new g1 --repos repo-a --json >/dev/null
"$ARB" new g2 --repos repo-a,repo-b --json >/dev/null

# `arb status` on a TTY opens the dashboard and lists groves and trees.
set +e
run_pty 'q' "$ARB" status
code=$?
set -e
[[ $code -eq 0 ]] || fail "dashboard exit code $code"
assert_contains "$(cat "$TMP/out")" "forest: $FOREST" "dashboard shows the forest root"
assert_contains "$(cat "$TMP/out")" "g1" "dashboard lists g1"
assert_contains "$(cat "$TMP/out")" "repo-a" "dashboard lists trees"
assert_not_contains "$(cat "$TMP/out")" "An unexpected error occurred" "dashboard clean exit"
pass "arb status on a TTY opens the dashboard with grove and tree rows"

# Down selects a tree row; c copies its path.
set +e
run_pty '\033[Bc|q' "$ARB" status
code=$?
set -e
[[ $code -eq 0 ]] || fail "copy exit code $code"
out="$(cat "$TMP/out")"
[[ "$out" == *"copied:"* || "$out" == *"clipboard unavailable"* ]] || fail "copy action produced no result line"
[[ "$out" == *"$FOREST/g1/repo-a"* ]] || fail "copy action did not name the selected tree path"
pass "c copies the selected row's path (AC-Q9 copy-path)"

# o opens the selected grove: the workspace file is generated even without an IDE.
set +e
run_pty 'o|q' "$ARB" status
code=$?
set -e
[[ $code -eq 0 ]] || fail "open exit code $code"
assert_contains "$(cat "$TMP/out")" "Opened grove g1" "open action reports the grove"
[[ -f "$FOREST/g1/g1.code-workspace" ]] || fail "open action did not generate the workspace file"
pass "o opens the selected grove and generates its workspace file"

# s syncs the selected grove fast-forward.
set +e
run_pty 's|q' "$ARB" status
code=$?
set -e
[[ $code -eq 0 ]] || fail "sync exit code $code"
assert_contains "$(cat "$TMP/out")" "synced 1 tree(s), 0 diverged" "sync action reports the result"
pass "s syncs the selected grove"

# p hands the terminal to the prune review and returns to a refreshed dashboard.
set +e
run_pty 'p|\033|q' "$ARB" status
code=$?
set -e
[[ $code -eq 0 ]] || fail "prune round-trip exit code $code"
assert_contains "$(cat "$TMP/out")" "Prune review" "p opened the prune review"
assert_contains "$(cat "$TMP/out")" "Prune cancelled" "Esc cancelled the review"
assert_contains "$(cat "$TMP/out")" "arb status" "dashboard returned after the review"
[[ -d "$FOREST/g1/repo-a" && -d "$FOREST/g2/repo-a" ]] || fail "prune round-trip removed trees"
pass "p opens the prune review and comes back to the dashboard"

# `arb status <grove>` filters the dashboard to that grove.
set +e
run_pty 'q' "$ARB" status g2
code=$?
set -e
[[ $code -eq 0 ]] || fail "filtered dashboard exit code $code"
assert_contains "$(cat "$TMP/out")" "g2" "filtered dashboard lists g2"
assert_not_contains "$(cat "$TMP/out")" "g1" "filtered dashboard hides g1"
pass "arb status <grove> filters the dashboard"

# --json on a TTY still prints one JSON document, not the dashboard.
set +e
run_pty '' "$ARB" status --json
code=$?
set -e
[[ $code -eq 0 ]] || fail "json-on-tty exit code $code"
assert_contains "$(cat "$TMP/out")" "schemaVersion" "json output on a TTY"
assert_not_contains "$(cat "$TMP/out")" "or click selects" "json on a TTY must not open the dashboard"
pass "arb status --json on a TTY prints JSON, not the dashboard"

# --watch auto-refreshes; q still quits promptly with the terminal restored.
set +e
run_pty 'q' "$ARB" status --watch
code=$?
set -e
[[ $code -eq 0 ]] || fail "watch exit code $code"
assert_contains "$(cat "$TMP/out")" "(watching)" "watch indicator shown"
pass "--watch shows the watching indicator and quits cleanly"

echo "ALL DASHBOARD CHECKS PASSED ($PASS)"
