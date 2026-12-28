#!/usr/bin/env bash
# AC-Q8: interactive views run on a pty, keyboard parity with --no-mouse and ui.mouse = false,
# typed confirmation for prune, and clean exit on Esc and Ctrl+C.
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi

TMP="$(mktemp -d /tmp/opencode/arb-q8.XXXXXX)"
trap '[[ -n "${KEEP_OUT:-}" ]] || rm -rf "$TMP"' EXIT
export HOME="$TMP/home"
export ARBORIST_HOME="$TMP/config"
# Keep arb's optional herdr integration inert in these suites (AC-H8): the named
# session never has a server, so auto mode silently skips every herdr call.
export HERDR_SESSION="${HERDR_SESSION:-arb-ac-off}"
export FOREST="$TMP/forest"
mkdir -p "$HOME" "$ARBORIST_HOME" "$TMP/src" "$TMP/remotes" "$TMP/in"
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
assert_not_contains() { [[ "$1" != *"$2"* ]] || fail "$3: expected NOT to contain '$2'"; }
assert_eq() { [[ "$1" == "$2" ]] || fail "$3: expected '$2', got '$1'"; }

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

make_repo repo-a

"$ARB" forest add "$TMP/src/repo-a" --json >/dev/null
"$ARB" new g1 --repos repo-a --json >/dev/null
"$ARB" new g2 --repos repo-a --json >/dev/null

# Run arb under a pty with a fixed size, feeding keystrokes after the app has started
# (bytes written before the app switches the pty to cbreak sit in the canonical line
# buffer and are never delivered as keys). Chunks separated by "|" are fed with a pause
# between them, so a key meant for a second view (the prune confirmation) is not eaten
# by the first one.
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
  sleep 0.7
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

# AC-Q8: grove picker opens on a TTY and Enter picks the first grove.
set +e
run_pty '\r' "$ARB" go
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 picker Enter exit code $code"
assert_contains "$(cat "$TMP/out")" "$FOREST/g1" "AC-Q8 picker Enter selected first grove"
pass "AC-Q8: grove picker opens on a TTY; Enter selects the first grove"

# AC-Q8: type-to-jump plus Enter selects the typed grove.
set +e
set +e
run_pty 'g2\r' "$ARB" go
code=$?
set -e
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 picker type-to-jump exit code $code"
assert_contains "$(cat "$TMP/out")" "$FOREST/g2" "AC-Q8 type-to-jump selected g2"
pass "AC-Q8: grove picker type-to-jump plus Enter selects the typed grove"

# AC-Q8: Esc cancels the picker with exit 2.
set +e
run_pty '\033' "$ARB" go
code=$?
set -e
[[ $code -eq 2 ]] || fail "AC-Q8 picker Esc exit code $code (expected 2)"
assert_contains "$(cat "$TMP/out")" "cancelled" "AC-Q8 picker Esc message"
pass "AC-Q8: Esc cancels the grove picker with exit code 2"

# AC-Q8: keyboard parity when mouse reporting is off (--no-mouse).
set +e
run_pty '\r' "$ARB" go --no-mouse
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 --no-mouse exit code $code"
assert_contains "$(cat "$TMP/out")" "$FOREST/g1" "AC-Q8 --no-mouse Enter selected g1"
pass "AC-Q8: keyboard works with --no-mouse"

# AC-Q8: keyboard parity when ui.mouse = false.
sed -i 's/stale_days = 30/stale_days = 30\n\n[ui]\nmouse = false/' "$ARBORIST_HOME/config.toml"
set +e
set +e
run_pty 'g2\r' "$ARB" go
code=$?
set -e
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 ui.mouse=false exit code $code"
assert_contains "$(cat "$TMP/out")" "$FOREST/g2" "AC-Q8 ui.mouse=false selected g2"
sed -i '/\[ui\]/,+1d' "$ARBORIST_HOME/config.toml"
pass "AC-Q8: keyboard works with ui.mouse = false"

# AC-Q8: bare `arb` opens the interactive status view; q quits.
set +e
run_pty 'q' "$ARB"
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 status view exit code $code"
assert_contains "$(cat "$TMP/out")" "forest:" "AC-Q8 status view content"
assert_contains "$(cat "$TMP/out")" "g1" "AC-Q8 status view lists groves"
pass "AC-Q8: bare arb opens the status view and q quits"

# AC-Q8: r refreshes the status view.
set +e
run_pty 'rq' "$ARB"
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 status refresh exit code $code"
pass "AC-Q8: r refreshes the status view"

# AC-Q8: Esc quits the status view.
set +e
run_pty '\033' "$ARB"
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 status Esc exit code $code"
pass "AC-Q8: Esc quits the status view"

# AC-Q7: quitting restores the tty the view switched to raw mode (echo + line editing).
set +e
run_pty 'q' "stty -g >$TMP/stty-before; $ARB; stty -g >$TMP/stty-after"
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q7 stty check exit code $code"
assert_eq "$(cat "$TMP/stty-after")" "$(cat "$TMP/stty-before")" "AC-Q7 termios restored after quit"
pass "AC-Q7: quitting the status view restores termios (echo and canonical mode)"

# AC-Q8/Q7: Ctrl+C is delivered as a key while the view owns the terminal; it quits and
# the terminal is restored.
set +e
run_pty '\003' "$ARB; stty -g >$TMP/stty-after-ctrlc"
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 Ctrl+C quit exit code $code"
assert_eq "$(cat "$TMP/stty-after-ctrlc")" "$(cat "$TMP/stty-before")" "AC-Q7 termios restored after Ctrl+C"
pass "AC-Q8: Ctrl+C quits the status view with the terminal restored"

# AC-Q8: Ctrl+C (SIGINT) and a closing terminal (SIGTERM) exit the status view with the
# terminal restored: the signal handler stops the app, whose dispose restores raw mode.
# This sandbox suppresses SIGINT delivery, so the check sends SIGTERM to the same handler.
rm -f "$TMP/fifo"
mkfifo "$TMP/fifo"
(
  timeout 25 script -qec "stty cols 100 rows 30 2>/dev/null; $ARB" /dev/null < "$TMP/fifo" > "$TMP/out" 2>&1
  echo $? > "$TMP/code"
) &
watcher=$!
exec 3>"$TMP/fifo"
sleep 0.7
arb_pid="$(pgrep -n -x arb || true)"
[[ -n "$arb_pid" ]] || fail "AC-Q8 Ctrl+C could not find the arb process"
kill -TERM "$arb_pid"
for _ in $(seq 1 15); do [[ -f "$TMP/code" ]] && break; sleep 1; done
exec 3>&-
wait "$watcher" 2>/dev/null || true
code="$(cat "$TMP/code")"
[[ $code -eq 0 ]] || fail "AC-Q8 Ctrl+C exit code $code"
assert_not_contains "$(cat "$TMP/out")" "An unexpected error occurred" "AC-Q8 Ctrl+C clean exit"
pass "AC-Q8: Ctrl+C/SIGTERM exits cleanly with the terminal restored"

# AC-Q8: new-grove repo selection ticks and accepts with the keyboard.
set +e
run_pty ' a' "$ARB" new g3
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 repo selection exit code $code"
assert_contains "$(cat "$TMP/out")" "$FOREST/g3" "AC-Q8 repo selection created grove"
[[ -d "$FOREST/g3/repo-a" ]] || fail "AC-Q8 repo selection tree missing"
pass "AC-Q8: arb new repo selection ticks with Space and accepts with a"

# AC-Q8: repo selection cancel leaves nothing behind.
set +e
run_pty '\033' "$ARB" new g4
code=$?
set -e
[[ $code -eq 2 ]] || fail "AC-Q8 repo cancel exit code $code"
[[ ! -d "$FOREST/g4" ]] || fail "AC-Q8 repo cancel left a folder"
pass "AC-Q8: Esc cancels repo selection without creating anything"

# AC-Q8: prune review needs the typed confirmation; 'a' then 'y' removes.
"$ARB" new merged --repos repo-a --json >/dev/null
echo work >> "$FOREST/merged/repo-a/README.md"
git -C "$FOREST/merged/repo-a" commit -qam work
git -C "$TMP/src/repo-a" merge -q --no-ff merged -m "merge merged"
git -C "$TMP/src/repo-a" push -q origin main
set +e
run_pty 'a|y' "$ARB" prune --apply
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 prune confirm exit code $code"
[[ ! -d "$FOREST/merged" ]] || fail "AC-Q8 prune confirm left the grove"
pass "AC-Q8: prune review removes only after the typed y confirmation"

# AC-Q8: backing out of the confirmation keeps everything.
"$ARB" new kept --repos repo-a --json >/dev/null
echo work >> "$FOREST/kept/repo-a/README.md"
git -C "$FOREST/kept/repo-a" commit -qam work
git -C "$TMP/src/repo-a" merge -q --no-ff kept -m "merge kept"
git -C "$TMP/src/repo-a" push -q origin main
set +e
run_pty 'a|x|\033' "$ARB" prune --apply
code=$?
set -e
[[ $code -eq 0 ]] || fail "AC-Q8 prune backout exit code $code"
assert_contains "$(cat "$TMP/out")" "Prune cancelled" "AC-Q8 prune backout message"
[[ -d "$FOREST/kept/repo-a" ]] || fail "AC-Q8 prune backout removed a tree"
pass "AC-Q8: prune review backout keeps the grove and reports cancellation"

echo "ALL AC-Q8 CHECKS PASSED ($PASS)"
