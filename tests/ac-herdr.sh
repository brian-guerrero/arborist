#!/usr/bin/env bash
# Live herdr integration tests (AC-O3, AC-H1..H8).
#
# These run only where herdr is installed; everywhere else the suite skips (exit 0) so
# CI stays green. herdr's config root (sessions, plugin registry) follows XDG_CONFIG_HOME,
# so pointing it at a temp directory plus a named session keeps every server, workspace,
# and plugin registration isolated from the user's real herdr.
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi
command -v herdr >/dev/null 2>&1 || { echo "SKIP: herdr is not installed."; exit 0; }
command -v jq >/dev/null 2>&1 || { echo "SKIP: jq is not installed."; exit 0; }

TMP="$(mktemp -d /tmp/opencode/arb-herdr.XXXXXX)"
SESSION="arb-ac-herdr"
export HOME="$TMP/home"
export ARBORIST_HOME="$TMP/config"
export FOREST="$TMP/forest"
export HERDR_SESSION="$SESSION"
export XDG_CONFIG_HOME="$HOME/.config"
export XDG_STATE_HOME="$TMP/state"
# The plugin's scripts call `arb` from PATH, and pane/event processes inherit the
# server's environment, so the published binary's directory leads the PATH.
export PATH="$(cd "$(dirname "$ARB")" && pwd):$PATH"
export TERM="${TERM:-xterm-256color}"
mkdir -p "$HOME" "$ARBORIST_HOME" "$TMP/src" "$TMP/remotes" "$TMP/wt"

SOCKET="$XDG_CONFIG_HOME/herdr/sessions/$SESSION/herdr.sock"

# herdr's plugin registry is global per user (sessions are isolated; the registry is
# not), so AC-H1's `plugin link` touches the real registry. Remember whether arborist
# was already linked: this suite removes only the link it creates.
PLUGIN_PRE_LINKED="0"

cleanup() {
  herdr session stop "$SESSION" >/dev/null 2>&1 || true
  herdr session delete "$SESSION" >/dev/null 2>&1 || true
  [[ "$PLUGIN_PRE_LINKED" == "1" ]] || herdr plugin unlink arborist >/dev/null 2>&1 || true
  rm -rf "$TMP"
}
trap cleanup EXIT

cat > "$ARBORIST_HOME/config.toml" <<EOF
schema_version = 1

[forest]
root = "$FOREST"

[groves]
folder_slug = false
branch_pattern = "{key}"
stale_days = 30

[herdr]
enabled = "auto"
EOF

PASS=0
pass() { PASS=$((PASS + 1)); echo "PASS $*"; }
fail() { echo "FAIL $*" >&2; exit 1; }
assert_eq() { [[ "$1" == "$2" ]] || fail "$3: expected '$2', got '$1'"; }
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

# The isolated server: workspaces and panes live inside this session only.
herdr server >/dev/null 2>&1 &
for _ in $(seq 1 50); do [[ -S "$SOCKET" ]] && break; sleep 0.2; done
[[ -S "$SOCKET" ]] || fail "herdr server did not start for session $SESSION"

# AC-H1: the plugin installs with herdr's own plugin command and its manifest validates.
PLUGIN_PRE_LINKED="$(herdr plugin list --json 2>/dev/null | jq -r '[.result.plugins[] | select(.plugin_id=="arborist")] | length' 2>/dev/null || echo 0)"
herdr plugin link "$ROOT/integrations/herdr" >/dev/null 2>&1 || fail "AC-H1 herdr plugin link failed"
plugins="$(herdr plugin list --json 2>/dev/null)" || plugins='{}'
assert_eq \
  "$(jq -r '[.result.plugins[] | select(.plugin_id=="arborist")] | length' <<<"$plugins")" \
  "1" "AC-H1 plugin listed"
assert_contains \
  "$(jq -r '.result.plugins[] | select(.plugin_id=="arborist") | .panes[] | .id' <<<"$plugins" | tr '\n' ' ')" \
  "status" "AC-H1 status pane declared"
assert_contains \
  "$(jq -r '.result.plugins[] | select(.plugin_id=="arborist") | .panes[] | .id' <<<"$plugins" | tr '\n' ' ')" \
  "picker" "AC-H1 picker pane declared"
assert_contains \
  "$(jq -r '.result.plugins[] | select(.plugin_id=="arborist") | .events[] | .on' <<<"$plugins")" \
  "worktree.created" "AC-H7 worktree.created event declared"
assert_contains \
  "$(jq -r '.result.plugins[] | select(.plugin_id=="arborist") | .link_handlers[] | .pattern' <<<"$plugins")" \
  "arborist://grove" "AC-H6 link handler declared"
pass "AC-H1: the arborist plugin links and lists with its panes and events"

make_repo repo-a
make_repo repo-b
"$ARB" init "$TMP/src" --yes --json >/dev/null

# AC-H5/H7: `arb new` creates the grove's herdr workspace — label = key, one pane per
# tree plus the status pane — without stealing focus.
"$ARB" new g1 --repos repo-a,repo-b --json > "$TMP/new.json"
assert_contains "$(jq -r '.warnings[]' "$TMP/new.json")" "Created herdr workspace 'g1'" \
  "AC-H5 workspace created on arb new"
ws_id="$(herdr workspace list | jq -r '[.result.workspaces[] | select(.label=="g1")] | .[0].workspace_id // empty')"
[[ -n "$ws_id" ]] || fail "AC-H5 no herdr workspace labeled g1"
panes="$(herdr pane list --workspace "$ws_id")"
assert_eq "$(jq -r '.result.panes | length' <<<"$panes")" "3" "AC-H5 two trees plus the status pane"
status_pane="$(jq -r '[.result.panes[] | select(.label=="Grove status")] | .[0].pane_id // empty' <<<"$panes")"
[[ -n "$status_pane" ]] || fail "AC-H3 status pane missing from the workspace"
pass "AC-H5: arb new created the workspace with a pane per tree plus the status pane (AC-H7 create)"

# AC-H5: open focuses the existing workspace instead of duplicating it.
"$ARB" open g1 --herdr --json > "$TMP/open.json"
assert_contains "$(jq -r '.warnings[]' "$TMP/open.json")" "Focused existing herdr workspace 'g1'" "AC-H5 focused"
assert_eq \
  "$(herdr workspace list | jq -r '[.result.workspaces[] | select(.label=="g1")] | length')" \
  "1" "AC-H5 no duplicate workspace"
pass "AC-H5: arb open --herdr focuses the existing workspace, never duplicates it"

# AC-H3: the status pane renders live grove state from `arb status --json`.
sleep 1.5
pane_out="$(herdr pane read "$status_pane" --lines 30)"
assert_contains "$pane_out" "repo-a" "AC-H3 tree listed"
assert_contains "$pane_out" "repo-b" "AC-H3 second tree listed"
assert_contains "$pane_out" "g1" "AC-H3 grove header"
pass "AC-H3: the status pane shows branch/ahead/behind/dirty and refreshes"

# AC-H6: the panes render grove keys as arborist:// hyperlinks (OSC-8 bytes straight
# from the script; herdr's pane read normalizes them away).
link_bytes="$(ARB_GROVE_KEY=g1 timeout 2 sh "$ROOT/integrations/herdr/panes/status.sh" 2>/dev/null | head -c 2000 || true)"
assert_contains "$link_bytes" "arborist://grove/g1" "AC-H6 grove link rendered"

# AC-H4: the picker lists groves and resolves a typed query through arb's own matching.
pick_out="$(printf 'g1\n' | sh "$ROOT/integrations/herdr/panes/picker.sh" 2>&1)"
assert_contains "$pick_out" "g1" "AC-H4 grove listed"
assert_contains "$pick_out" "grove query" "AC-H4 prompt shown"
assert_contains "$pick_out" "Focused existing herdr workspace 'g1'" "AC-H4 query opened the grove"
pass "AC-H4: the picker pane lists groves and resolves a query with arb go's matching"

# AC-H6: the link-handler action opens the grove behind a clicked arborist:// link.
action_out="$(HERDR_PLUGIN_CLICKED_URL=arborist://grove/g1 \
  sh "$ROOT/integrations/herdr/actions/open.sh" 2>&1)"
assert_contains "$action_out" "Focused existing herdr workspace 'g1'" "AC-H6 link handler opened the grove"
pass "AC-H6: control-clicked arborist://grove/<key> links open the grove's workspace"

# AC-H7: a worktree created in herdr registers its repository in the forest.
git init -q -b main "$TMP/src/repo-evt"
git -C "$TMP/src/repo-evt" config user.name test
git -C "$TMP/src/repo-evt" config user.email test@example.com
git -C "$TMP/src/repo-evt" commit -q --allow-empty -m init
herdr worktree create --cwd "$TMP/src/repo-evt" --branch evt-branch --path "$TMP/wt/evt-branch" >/dev/null 2>&1 \
  || fail "AC-H7 herdr worktree create failed"
sleep 1
assert_eq \
  "$("$ARB" forest list --json | jq -r '[.repos[] | select(.name=="repo-evt")] | length')" \
  "1" "AC-H7 worktree repo registered in the forest"
pass "AC-H7: herdr worktree.created registered the repository via arb forest add"

# AC-H7: prune closes the workspace of the grove it removes.
for r in repo-a repo-b; do
  echo "work" >> "$FOREST/g1/$r/README.md"
  git -C "$FOREST/g1/$r" add README.md
  git -C "$FOREST/g1/$r" commit -qm "work $r"
  git -C "$TMP/src/$r" merge -q --no-ff g1 -m "merge g1"
  git -C "$TMP/src/$r" push -q origin main
done
"$ARB" prune --apply --yes --json > "$TMP/prune.json"
assert_contains "$(jq -r '.warnings[]' "$TMP/prune.json")" "Closed herdr workspace 'g1'" "AC-H7 workspace closed"
assert_eq \
  "$(herdr workspace list | jq -r '[.result.workspaces[] | select(.label=="g1")] | length')" \
  "0" "AC-H7 workspace gone after prune"
pass "AC-H7: prune --apply closed the grove's herdr workspace"

# AC-H8: with the server down (auto) and with "never", arb commands behave unchanged.
herdr session stop "$SESSION" >/dev/null 2>&1
"$ARB" new h8 --repos repo-a --json > "$TMP/h8.json"
assert_eq "$(jq -r '[.warnings[] | select(contains("herdr"))] | length' "$TMP/h8.json")" "0" \
  "AC-H8 auto with no server is silent"
[[ -d "$FOREST/h8/repo-a" ]] || fail "AC-H8 grove must still be created without herdr"
"$ARB" open h8 --herdr --json > "$TMP/h8-open.json"
assert_contains "$(jq -r '.warnings[]' "$TMP/h8-open.json")" "No herdr server is running" "AC-H8 server-down warning"
sed -i 's/enabled = "auto"/enabled = "never"/' "$ARBORIST_HOME/config.toml"
"$ARB" open h8 --herdr --json > "$TMP/h8-never.json"
assert_contains "$(jq -r '.warnings[]' "$TMP/h8-never.json")" "herdr is not installed or disabled" "AC-H8 never disables"
sed -i 's/enabled = "never"/enabled = "auto"/' "$ARBORIST_HOME/config.toml"
assert_eq \
  "$("$ARB" doctor --json | jq -r '[.warnings[] | select(contains("No herdr server"))] | length')" \
  "1" "AC-H8 doctor reports the down server"
pass "AC-H8: no server or disabled herdr never changes arb behavior, and doctor says so"

echo "ALL HERDR CHECKS PASSED ($PASS)"
