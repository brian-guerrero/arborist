#!/usr/bin/env bash
# The prune review screen (AC-Q8 + the interactive prune decisions):
#   - plain `arb prune` on a TTY opens the review; the typed 'y' only shows the plan (AC-P1)
#   - a zero-commit branch (a fresh grove still sitting on the default branch's tip) is not a
#     `merged` candidate: nothing is pre-ticked for it, but it stays tickable by hand
#   - `arb prune --apply` removes exactly the ticked trees after the typed 'y'
#   - individual worktrees are removable by ticking one tree; the grove keeps the rest
#   - ticking a grove row ticks every removable tree, and the grove folder goes when empty
#   - dirty and unpushed trees are listed but locked; --force-local-commits unlocks AC-P6's case
#   - `arb grove remove` on the last tree removes the grove (metadata and folder included)
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi

TMP="$(mktemp -d /tmp/opencode/arb-prune-ui.XXXXXX)"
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
assert_eq() { [[ "$1" == "$2" ]] || fail "$3: expected '$2', got '$1'"; }
assert_contains() { [[ "$1" == *"$2"* ]] || fail "$3: expected to contain '$2', got: $1"; }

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

# Merge a grove's branch into main in the source repo and push, so the tree becomes a
# clean `merged` prune candidate.
merge_grove() {
  local grove="$1" repo="$2"
  echo "$grove work" >> "$FOREST/$grove/$repo/README.md"
  git -C "$FOREST/$grove/$repo" commit -qam "$grove work"
  git -C "$TMP/src/$repo" merge -q --no-ff "$grove" -m "merge $grove"
  git -C "$TMP/src/$repo" push -q origin main
}

# Run arb under a pty with a fixed size, feeding keystrokes after the app has started.
# Chunks separated by "|" are fed with a pause between them, so a key meant for a second
# view (the prune confirmation) is not eaten by the first one. The initial pause is long
# enough for the prune model (one git evaluation per tree) to finish before the first key;
# keys fed earlier would sit in the canonical line buffer and never reach the view.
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

# Fixture groves, in creation order (the review lists them in this order):
#   merged  repo-a          clean merged candidate (pre-ticked)
#   manual  repo-a, repo-b  fresh zero-commit trees (not candidates, tickable by hand)
#   locked  repo-b          dirty tree (locked)
"$ARB" new merged --repos repo-a --json >/dev/null
merge_grove merged repo-a
"$ARB" new manual --repos repo-a,repo-b --json >/dev/null
"$ARB" new locked --repos repo-b --json >/dev/null
echo "wip" >> "$FOREST/locked/repo-b/README.md"

# AC-P1: a zero-commit branch is not a merged candidate; a worked branch is.
assert_eq "$("$ARB" prune --json | jq -r '[.candidates[] | select(.grove=="manual")] | length')" "0" "fresh grove must not be a candidate"
assert_eq "$("$ARB" prune --json | jq -r '[.candidates[] | select(.grove=="merged")] | length')" "1" "worked grove stays a candidate"
assert_eq "$("$ARB" status manual --json --offline | jq -r '.groves[0].trees[0].pruneCandidate')" "null" "fresh tree has no pruneCandidate badge"
pass "a zero-commit branch is not a merged candidate (AC-P1)"

# Plain `arb prune` on a TTY is the review; the typed 'y' shows the plan and removes nothing.
set +e
run_pty 'a|y' "$ARB" prune
code=$?
set -e
[[ $code -eq 0 ]] || fail "dry-run review exit code $code"
assert_contains "$(cat "$TMP/out")" "Prune review (dry run)" "dry-run review opened"
assert_contains "$(cat "$TMP/out")" "0/2 ticked" "fresh grove is not pre-ticked"
assert_contains "$(cat "$TMP/out")" "Would remove grove merged" "dry-run plan lists the grove"
assert_contains "$(cat "$TMP/out")" "arb prune --apply" "dry-run plan names the apply command"
[[ -d "$FOREST/merged/repo-a" ]] || fail "dry-run plan removed a tree"
pass "plain arb prune on a TTY shows the plan after the typed y and removes nothing (AC-P1)"

# `arb prune --apply` on a TTY removes the pre-ticked candidate after the typed 'y'.
# The fresh manual trees are not candidates, so nothing else is pre-ticked.
set +e
run_pty 'a|y' "$ARB" prune --apply
code=$?
set -e
[[ $code -eq 0 ]] || fail "apply exit code $code"
[[ ! -d "$FOREST/merged" ]] || fail "apply left the merged grove"
git -C "$TMP/src/repo-a" show-ref --verify --quiet "refs/heads/merged" && fail "apply kept the merged branch"
[[ -d "$FOREST/manual/repo-a" && -d "$FOREST/manual/repo-b" ]] || fail "apply removed an unticked fresh grove"
pass "arb prune --apply removes the pre-ticked candidate grove and its branch"

# Ticking one tree removes just that tree; the grove keeps the rest.
# Rows: 0 manual(grove) 1 manual/repo-a 2 manual/repo-b 3 locked(grove) 4 locked/repo-b.
set +e
run_pty '\033[B| |a|y' "$ARB" prune --apply
code=$?
set -e
[[ $code -eq 0 ]] || fail "single-tree apply exit code $code"
assert_contains "$(cat "$TMP/out")" "Prune review" "review opened for single-tree apply"
[[ ! -d "$FOREST/manual/repo-b" ]] || fail "ticked tree manual/repo-b was not removed"
[[ -d "$FOREST/manual/repo-a" ]] || fail "unticked tree manual/repo-a was removed"
assert_contains "$(cat "$TMP/out")" "Partial grove: manual keeps its remaining trees." "partial grove reported"
assert_eq "$("$ARB" status manual --json --offline | jq -r '.groves[0].trees | length')" "1" "manual has one tree left"
pass "ticking a single worktree removes only it and the grove keeps its remaining trees"

# The grove row ticks and unticks every removable tree; the grove folder goes when empty.
"$ARB" new whole --repos repo-a,repo-b --json >/dev/null
# Rows: 0 manual(grove) 1 manual/repo-a 2 locked(grove) 3 locked/repo-b 4 whole(grove) 5 whole/repo-a 6 whole/repo-b.
set +e
run_pty '\033[B\033[B\033[B| |a|y' "$ARB" prune --apply
code=$?
set -e
[[ $code -eq 0 ]] || fail "grove-row apply exit code $code"
[[ ! -d "$FOREST/whole" ]] || fail "grove-row tick left the whole grove folder"
[[ -d "$FOREST/manual/repo-a" ]] || fail "grove-row tick also removed manual/repo-a"
assert_eq "$("$ARB" status --json --offline | jq -r '[.groves[] | select(.name=="whole")] | length')" "0" "whole grove still in state"
pass "the grove row ticks all trees at once, and the whole grove is removed"

# A locked (dirty) tree is listed but refuses to tick; nothing is removed.
# Rows: 0 manual(grove) 1 manual/repo-a 2 locked(grove) 3 locked/repo-b.
set +e
run_pty '\033[B\033[B| |a|y|\033' "$ARB" prune --apply
code=$?
set -e
[[ $code -eq 0 ]] || fail "locked review exit code $code"
assert_contains "$(cat "$TMP/out")" "LOCKED" "locked row is marked"
assert_contains "$(cat "$TMP/out")" "uncommitted" "locked reason is shown"
assert_contains "$(cat "$TMP/out")" "Prune cancelled" "locked review cancelled"
[[ -d "$FOREST/locked/repo-b" ]] || fail "locked tree was removed"
[[ -d "$FOREST/manual/repo-a" ]] || fail "unticked manual tree was removed"
pass "a dirty tree is locked, cannot be ticked, and survives the review (AC-P2/Q2)"

# AC-P6: a merged branch with extra local commits is unsafe; --force-local-commits unlocks it.
"$ARB" new unsafe --repos repo-a --json >/dev/null
merge_grove unsafe repo-a
echo "extra" >> "$FOREST/unsafe/repo-a/README.md"
git -C "$FOREST/unsafe/repo-a" add README.md
git -C "$FOREST/unsafe/repo-a" commit -qm "extra local commit"
assert_eq "$("$ARB" prune --json | jq -r '[.candidates[] | select(.grove=="unsafe")][0].reason')" "unsafe" "unsafe reason in JSON"
# Rows: 0 manual(grove) 1 manual/repo-a 2 locked(grove) 3 locked/repo-b 4 unsafe(grove) 5 unsafe/repo-a.
set +e
run_pty '\033[B\033[B\033[B\033[B| |a|y' "$ARB" prune --apply --force-local-commits
code=$?
set -e
[[ $code -eq 0 ]] || fail "force-local-commits apply exit code $code"
[[ ! -d "$FOREST/unsafe" ]] || fail "--force-local-commits left the unsafe grove"
[[ -d "$FOREST/manual/repo-a" ]] || fail "force apply also removed manual/repo-a"
pass "--force-local-commits unlocks the merged-with-local-commits tree (AC-P6)"

# --dry-run overrides --apply even on a TTY. Nothing is pre-ticked (only fresh groves remain),
# so the sequence ticks a tree by hand before accepting.
set +e
run_pty ' |a|y' "$ARB" prune --apply --dry-run
code=$?
set -e
[[ $code -eq 0 ]] || fail "--dry-run override exit code $code"
assert_contains "$(cat "$TMP/out")" "Prune review (dry run)" "--dry-run override opened the dry-run review"
[[ -d "$FOREST/locked/repo-b" ]] || fail "--dry-run override removed a tree"
[[ -d "$FOREST/manual/repo-a" ]] || fail "--dry-run override removed a tree"
pass "--dry-run overrides --apply on a TTY"

# `arb grove remove` on the last tree removes the grove itself.
"$ARB" grove remove manual repo-a --json >/dev/null
[[ ! -d "$FOREST/manual" ]] || fail "grove remove left the emptied grove folder"
assert_eq "$("$ARB" status --json --offline | jq -r '[.groves[] | select(.name=="manual")] | length')" "0" "emptied grove still in state"
pass "arb grove remove on the last tree removes the grove entry and folder"

# Grove metadata (.arborist) does not keep a pruned grove folder alive.
"$ARB" new meta --repos repo-a --json >/dev/null
merge_grove meta repo-a
"$ARB" grove meta set meta ticket T-1 --json >/dev/null
[[ -d "$FOREST/meta/.arborist" ]] || fail "meta fixture missing .arborist"
set +e
run_pty 'a|y' "$ARB" prune --apply
code=$?
set -e
[[ $code -eq 0 ]] || fail "meta prune exit code $code"
[[ ! -d "$FOREST/meta" ]] || fail "meta kept the pruned grove folder"
pass "a fully pruned grove folder is deleted even with .arborist metadata inside"

# Ctrl+C cancels the review with the terminal restored.
set +e
run_pty '\003' "$ARB" prune
code=$?
set -e
[[ $code -eq 0 ]] || fail "Ctrl+C exit code $code"
assert_contains "$(cat "$TMP/out")" "Prune cancelled" "Ctrl+C cancelled the review"
pass "Ctrl+C cancels the prune review cleanly"

echo "ALL PRUNE-UI CHECKS PASSED ($PASS)"
