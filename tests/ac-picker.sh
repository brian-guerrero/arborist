#!/usr/bin/env bash
# The grove picker upgrade (the picker decisions):
#   - an incremental filter with a visible query and live match count (AC-N7 normalization)
#   - Backspace edits the query; Enter picks the highlighted row
#   - Enter with no matches is a no-op; Esc cancels
#   - per-grove dirty badges fill in from background git reads without blocking the picker
#   - an ambiguous prefix opens the picker pre-filtered (AC-N4); slugs show in rows (AC-N10)
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi

TMP="$(mktemp -d /tmp/opencode/arb-picker.XXXXXX)"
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
assert_contains() { [[ "$1" == *"$2"* ]] || fail "$3: expected to contain '$2', got: $1"; }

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
  sleep 0.9
  exec 3>&-
  wait "$watcher"
  local code
  code="$(cat "$TMP/code")"
  return "$code"
}

make_repo repo-a
"$ARB" forest add "$TMP/src/repo-a" --json >/dev/null
"$ARB" new g1 --repos repo-a --json >/dev/null
"$ARB" new g2 --repos repo-a --json >/dev/null
"$ARB" new T-90 --repos repo-a --json >/dev/null
"$ARB" new dirtyg --repos repo-a --json >/dev/null
echo "wip" >> "$FOREST/dirtyg/repo-a/README.md"

# Typing filters incrementally; Enter picks the highlighted row.
set +e
run_pty 'g2\r' "$ARB" go
code=$?
set -e
[[ $code -eq 0 ]] || fail "filter pick exit code $code"
assert_contains "$(cat "$TMP/out")" "filter: g2" "filter line shows the query"
assert_contains "$(cat "$TMP/out")" "$FOREST/g2" "filtered pick opened g2"
pass "typing filters the picker and Enter picks the match"

# AC-N7 in the filter: t90 matches T-90 through key normalization.
set +e
run_pty 't90\r' "$ARB" go
code=$?
set -e
[[ $code -eq 0 ]] || fail "normalized filter exit code $code"
assert_contains "$(cat "$TMP/out")" "$FOREST/T-90" "normalized filter opened T-90"
pass "the filter matches through AC-N7 key normalization"

# Backspace edits the query back to a match.
set +e
run_pty 'g2z|\177|\r' "$ARB" go
code=$?
set -e
[[ $code -eq 0 ]] || fail "backspace exit code $code"
assert_contains "$(cat "$TMP/out")" "0 match(es)" "no-match state is shown"
assert_contains "$(cat "$TMP/out")" "$FOREST/g2" "backspace restored the match"
pass "Backspace edits the query and restores matches"

# Dirty badges fill in without blocking the picker.
set +e
run_pty '\r' "$ARB" go
code=$?
set -e
[[ $code -eq 0 ]] || fail "badge exit code $code"
assert_contains "$(cat "$TMP/out")" "dirty" "dirty badge is shown"
assert_contains "$(cat "$TMP/out")" "$FOREST/g1" "Enter still picked the first grove"
pass "per-grove dirty badges fill in from background git reads"

# Enter with no matches is a no-op; Esc cancels with exit 2.
set +e
run_pty 'zz|\r|\033' "$ARB" go
code=$?
set -e
[[ $code -eq 2 ]] || fail "no-match cancel exit code $code (expected 2)"
assert_contains "$(cat "$TMP/out")" "0 match(es)" "no-match state is shown"
assert_contains "$(cat "$TMP/out")" "cancelled" "cancel message"
pass "Enter with no matches does nothing and Esc cancels"

# AC-N4: an ambiguous prefix on a TTY opens the picker pre-filtered instead of failing.
"$ARB" new fix-alpha --repos repo-a --json >/dev/null
"$ARB" new fix-beta --repos repo-a --json >/dev/null
set +e
run_pty '\r' "$ARB" go fix
code=$?
set -e
[[ $code -eq 0 ]] || fail "ambiguous prefix picker exit code $code"
assert_contains "$(cat "$TMP/out")" "filter: fix" "picker pre-filtered with the ambiguous prefix"
assert_contains "$(cat "$TMP/out")" "$FOREST/fix-alpha" "Enter picked the first candidate"
pass "an ambiguous prefix opens the picker pre-filtered and Enter resolves it (AC-N4)"

# AC-N10: the slug appears in the picker rows next to the key.
"$ARB" new slugged "Pretty Title" --repos repo-a --json >/dev/null
set +e
run_pty '\r' "$ARB" go
code=$?
set -e
[[ $code -eq 0 ]] || fail "slug picker exit code $code"
assert_contains "$(cat "$TMP/out")" "Pretty Title" "slug shown in the picker"
pass "the grove picker shows each grove's slug (AC-N10)"

echo "ALL PICKER CHECKS PASSED ($PASS)"
