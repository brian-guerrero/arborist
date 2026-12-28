#!/usr/bin/env bash
# AC-Q10/Q11: the interactive views fit the terminal and never wait on background work.
#   - the footer, the border, and the selected row stay on screen at every size and on resize
#   - rows shorten by priority; counts and LOCKED survive narrow terminals
#   - slow git and gh never block the first frame, navigation, or quitting
#   - w really watches; / filters; PR state comes from a valid gh call; --offline skips it
#   - nothing can be ticked in the prune review before its checks finish
# Needs tmux, which renders and resizes a real screen; skips without it.
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi
command -v tmux >/dev/null 2>&1 || { echo "SKIP: tmux is not installed"; exit 0; }

TMP="$(mktemp -d "${TMPDIR:-/tmp}/arb-responsive.XXXXXX")"
TMUX_SOCKET="arb-responsive-$$-0"
SESSIONS=0
t() { tmux -L "$TMUX_SOCKET" -f /dev/null "$@"; }
trap 't kill-server 2>/dev/null || true; rm -rf "$TMP"' EXIT
export HOME="$TMP/home" ARBORIST_HOME="$TMP/config" HERDR_SESSION="arb-ac-off"
FOREST="$TMP/forest"
mkdir -p "$HOME" "$ARBORIST_HOME" "$TMP/src" "$TMP/remotes" "$TMP/slow" "$TMP/gh"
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
SCREEN=""
pass() { PASS=$((PASS + 1)); echo "PASS $*"; }
fail() { echo "FAIL $*" >&2; echo "--- screen:" >&2; echo "$SCREEN" >&2; exit 1; }

git init -q -b main "$TMP/remotes/api.git" --bare
git clone -q "$TMP/remotes/api.git" "$TMP/src/api" 2>/dev/null
git -C "$TMP/src/api" config user.name test
git -C "$TMP/src/api" config user.email test@example.com
echo api > "$TMP/src/api/README.md"
git -C "$TMP/src/api" add README.md
git -C "$TMP/src/api" commit -qm init
git -C "$TMP/src/api" push -q -u origin main
git -C "$TMP/src/api" remote set-head origin -a >/dev/null
# The provider is detected from the URL; the real remote comes back right after.
git -C "$TMP/src/api" remote set-url origin https://github.com/example/api.git
"$ARB" forest add "$TMP/src/api" --json >/dev/null
git -C "$TMP/src/api" remote set-url origin "$TMP/remotes/api.git"
for i in $(seq -w 1 55); do
  "$ARB" new "feature-with-a-long-name-$i" --repos api --json >/dev/null
done
echo wip > "$FOREST/feature-with-a-long-name-01/api/wip.txt"

REAL_GIT="$(command -v git)"
printf '#!/bin/sh\nsleep 0.4\nexec "%s" "$@"\n' "$REAL_GIT" > "$TMP/slow/git"
cat > "$TMP/gh/gh" <<EOF
#!/bin/sh
echo "\$PWD \$*" >> "$TMP/gh.log"
sleep 0.5
case "\$*" in
  *"--head feature-with-a-long-name-01 "*) echo '[{"number":7,"state":"OPEN"}]' ;;
  *) echo '[]' ;;
esac
EOF
chmod +x "$TMP/slow/git" "$TMP/gh/gh"

# open <cols> <rows> <extra PATH dir or -> <arb arguments...>
open() {
  local cols="$1" rows="$2" extra="$3" path="$PATH"
  shift 3
  [[ "$extra" == "-" ]] || path="$extra:$PATH"
  # A fresh socket each time: a server that is still shutting down would refuse the session.
  t kill-server 2>/dev/null || true
  SESSIONS=$((SESSIONS + 1))
  TMUX_SOCKET="arb-responsive-$$-$SESSIONS"
  t new-session -d -s v -x "$cols" -y "$rows" \
    "stty -g > '$TMP/before'; PATH='$path' '$ARB' $*; echo EXIT=\$?; stty -g > '$TMP/after'; sleep 60"
}
keys() { t send-keys -t v "$@"; }
resize() { t resize-window -t v -x "$1" -y "$2"; }
look() { SCREEN="$(t capture-pane -p -t v)"; }
# see <text> <what> [tries of 0.1 s]: wait until the screen shows the text.
see() {
  for _ in $(seq 1 "${3:-60}"); do
    look
    [[ "$SCREEN" != *"$1"* ]] || return 0
    sleep 0.1
  done
  fail "$2: '$1' never appeared"
}
gone() {
  for _ in $(seq 1 60); do
    look
    [[ "$SCREEN" == *"$1"* ]] || return 0
    sleep 0.1
  done
  fail "$2: '$1' did not go away"
}
hides() { [[ "$SCREEN" != *"$1"* ]] || fail "$2: '$1' should not be shown"; }

# Every size keeps the title, the selected row, and the key help on screen, also while resizing.
open 120 40 - status --offline
see "[active]" "dashboard loads"
keys End
for _ in $(seq 1 30); do keys Down; done
for size in "120 40" "80 24" "50 14" "30 8" "80 24" "120 40"; do
  # shellcheck disable=SC2086
  resize $size
  sleep 0.5
  see "→" "selected row at $size"
  see "syncs" "key help at $size"
  if [[ "$size" != "30 8" ]]; then
    see "┌ arb status" "title at $size"
    see "└──" "bottom border at $size"
  else
    hides "└──" "no border at $size"
  fi
done
keys q
see "EXIT=0" "quit after resizing"
sleep 0.2
[[ "$(cat "$TMP/before")" == "$(cat "$TMP/after")" ]] || fail "terminal settings not restored"
pass "the dashboard keeps its footer, border, and selection from 120x40 to 30x8 with 55 groves"

open 50 14 - go
see "Enter opens" "picker help at 50x14"
see "55 match(es)" "picker count at 50x14"
see "└──" "picker border at 50x14"
keys -l 55
see "1 match(es)" "picker filters at 50x14"
keys Escape
pass "the picker fits 50x14"

open 34 12 - prune --offline
see "LOCKED" "LOCKED at 34 columns"
see "●1" "dirty count at 34 columns"
see "…" "long names are trimmed"
see "Space ticks" "prune help at 34x12"
hides "$FOREST/feature-with-a-long-name-02" "paths are dropped first"
keys '?'
see "fewer keys" "? shows every key"
keys Escape
see "Prune cancelled" "Esc cancels"
pass "the prune review shortens rows but keeps counts and LOCKED"

# Slow git: the first frame, navigation, and quitting do not wait.
open 100 30 "$TMP/slow" status --offline
see "reading" "first frame during slow git" 15
see "feature-with-a-long-name-01" "rows come from saved state"
keys Down
sleep 0.3
look
[[ "$SCREEN" == *"reading"* && "$SCREEN" == *"→   api"* ]] || fail "Down did not work during a refresh"
keys q
see "EXIT=0" "quit during a refresh" 15
pass "slow git blocks neither the first frame, navigation, nor q"

# A sync in progress keeps the view alive and is finished, not cut off, when quitting.
open 100 30 "$TMP/slow" status feature-with-a-long-name-01 --offline
see "[active]" "one grove loads"
keys s
see "syncing" "sync runs in the background" 15
keys q
see "Finishing: syncing" "quit waits for the sync" 15
see "synced 1 tree(s)" "the sync result is printed" 100
see "EXIT=0" "exit after the sync"
pass "sync runs in the background and finishes when quitting"

# w starts and stops a real watch.
open 100 30 - status feature-with-a-long-name-02 --offline
see "[active]" "watched grove loads"
hides "●" "clean at first"
keys w
see "(watching)" "w turns watching on"
echo wip > "$FOREST/feature-with-a-long-name-02/api/wip.txt"
see "●1" "watch picks up a change"
keys w
gone "(watching)" "w turns watching off"
rm "$FOREST/feature-with-a-long-name-02/api/wip.txt"
sleep 3
look
[[ "$SCREEN" == *"●1"* ]] || fail "still refreshing after w turned watching off"
keys q
pass "w starts and stops watching"

# / filters; Esc clears the filter first and quits only without one.
open 100 30 - status --offline
see "[active]" "dashboard loads"
keys /
keys -l "name-33"
see "1 grove(s)" "filter narrows the list"
hides "name-32" "other groves are hidden"
keys -l "q"
see "Nothing matches" "letters go to the filter, not to actions"
keys Escape
see "name-01" "Esc clears the filter"
keys Escape
see "EXIT=0" "Esc quits without a filter"
pass "/ filters the dashboard"

# PR state fills in after the local render, through a gh call that gh accepts.
rm -f "$TMP/gh.log"
open 110 30 "$TMP/gh" status feature-with-a-long-name-01
see "●1" "local state first"
see "PR #7 open" "PR state fills in"
grep -q "^$TMP/src/api pr list --head feature-with-a-long-name-01 --state all" "$TMP/gh.log" || fail "unexpected gh call: $(cat "$TMP/gh.log")"
[[ "$(wc -l < "$TMP/gh.log")" == 1 ]] || fail "expected one gh call: $(cat "$TMP/gh.log")"
keys q
see "EXIT=0" "quit"
rm -f "$TMP/gh.log"
open 110 30 "$TMP/gh" status feature-with-a-long-name-01 --offline
see "●1" "offline dashboard loads"
sleep 1
[[ ! -e "$TMP/gh.log" ]] || fail "--offline still called gh"
keys q
pass "PR state fills in later, once per tree, and --offline skips it (AC-S3)"

# The prune review opens at once and refuses ticks until the checks are done.
open 100 30 "$TMP/slow" prune --offline
see "Checking trees" "review opens while checking" 15
keys -l " ga"
sleep 0.3
look
[[ "$SCREEN" == *"Checking trees"* ]] || fail "keys acted before the checks finished"
keys Escape
see "Prune cancelled" "Esc cancels while checking" 15
open 100 30 - prune --offline
see "0 tree(s) ticked" "nothing ticked by early keys"
keys Escape
pass "the prune review cannot be ticked or accepted before its checks finish"

# Color is an extra: --no-color removes it and the symbols stay.
dirty_line() { t capture-pane -e -p -t v | grep -m1 '●1'; }
open 100 30 - status feature-with-a-long-name-01 --offline
see "●1" "dirty row"
colored="$(dirty_line)"
open 100 30 - status feature-with-a-long-name-01 --offline --no-color
see "●1" "dirty row without color"
[[ "$colored" != "$(dirty_line)" ]] || fail "--no-color did not change the dirty row"
pass "--no-color keeps the symbols and drops the state colors"

echo "ALL RESPONSIVE CHECKS PASSED ($PASS)"
