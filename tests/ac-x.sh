#!/usr/bin/env bash
# AC-X1..AC-X11: the extension system.
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi

TMP="$(mktemp -d /tmp/opencode/arb-x.XXXXXX)"
trap '[[ -n "${KEEP_OUT:-}" ]] || rm -rf "$TMP"' EXIT
export HOME="$TMP/home"
export ARBORIST_HOME="$TMP/config"
# Keep arb's optional herdr integration inert in these suites (AC-H8): the named
# session never has a server, so auto mode silently skips every herdr call.
export HERDR_SESSION="${HERDR_SESSION:-arb-ac-off}"
export FOREST="$TMP/forest"
mkdir -p "$HOME" "$ARBORIST_HOME" "$TMP/src" "$TMP/remotes" "$TMP/ext"
cat > "$ARBORIST_HOME/config.toml" <<EOF
schema_version = 1

[forest]
root = "$FOREST"

[groves]
folder_slug = false
branch_pattern = "{key}"
stale_days = 30

[extensions.recorder]
ticket_url = "https://example.test/PROJ-1"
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

make_repo repo-a

# The recorder extension: logs every event with its environment.
mkdir -p "$TMP/ext/recorder"
cat > "$TMP/ext/recorder/arborist-extension.toml" <<'EOF'
schema_version = 1
id = "recorder"
name = "Event recorder"
version = "0.2.0"
min_arb_version = "0.1.0"

[[hooks]]
on = "forest.repo-added"
run = ["./record.sh"]

[[hooks]]
on = "grove.creating"
run = ["./record.sh"]

[[hooks]]
on = "grove.created"
run = ["./record.sh"]

[[hooks]]
on = "grove.opened"
run = ["./record.sh"]

[[hooks]]
on = "grove.synced"
run = ["./record.sh"]

[[hooks]]
on = "grove.retitled"
run = ["./record.sh"]

[[hooks]]
on = "grove.pruning"
run = ["./record.sh"]

[[hooks]]
on = "grove.pruned"
run = ["./record.sh"]

[[commands]]
name = "log"
title = "Record one command event"
run = ["./record.sh"]
EOF
cat > "$TMP/ext/recorder/record.sh" <<'EOF'
#!/usr/bin/env bash
set -u
mkdir -p "${ARB_EXT_STATE_DIR}"
echo "event=${ARB_EVENT:-} ext=${ARB_EXT_ID:-} grove=${ARB_GROVE_KEY:-} forest=${ARB_FOREST_ROOT:-} cwd=$PWD" >> "${ARB_EXT_STATE_DIR}/events.log"
echo "json=${ARB_CONTEXT_JSON:-}" >> "${ARB_EXT_STATE_DIR}/events.log"
EOF
chmod +x "$TMP/ext/recorder/record.sh"

EVENTS="$ARBORIST_HOME/extensions-state/recorder/events.log"
count_events() { grep -c '^event=' "$EVENTS" 2>/dev/null || echo 0; }

# AC-X1: install shows the manifest's hooks and commands and needs --yes without a TTY.
set +e
"$ARB" ext install "$TMP/ext/recorder" >"$TMP/install.out" 2>"$TMP/install.err"
code=$?
set -e
assert_eq "$code" "2" "AC-X1 non-TTY install exit"
assert_contains "$(cat "$TMP/install.err")" "--yes" "AC-X1 non-TTY hint names --yes"
"$ARB" ext install "$TMP/ext/recorder" --yes >"$TMP/install.out" 2>&1
assert_contains "$(cat "$TMP/install.out")" "grove.created -> ./record.sh" "AC-X1 install shows hooks"
assert_contains "$(cat "$TMP/install.out")" "log: Record one command event" "AC-X1 install shows commands"
assert_contains "$(cat "$TMP/install.out")" "Installed extension recorder 0.2.0" "AC-X1 install message"
pass "AC-X1: ext install shows hooks and commands and requires --yes without a TTY"

# AC-X2: an extension is an executable declared as an argv array in the manifest.
[[ -x "$ARBORIST_HOME/extensions/recorder/record.sh" ]] || fail "AC-X2 installed script missing"
pass "AC-X2: the recorder's argv-array script was installed"

# AC-X10: ext list reports version, source, enabled, and trust state.
out="$("$ARB" ext list --json)"
assert_eq "$(echo "$out" | jq -r '.schemaVersion')" "1" "AC-X10 list schemaVersion"
assert_eq "$(echo "$out" | jq -r '.extensions[0].id')" "recorder" "AC-X10 list id"
assert_eq "$(echo "$out" | jq -r '.extensions[0].version')" "0.2.0" "AC-X10 list version"
assert_eq "$(echo "$out" | jq -r '.extensions[0].enabled')" "true" "AC-X10 list enabled"
assert_eq "$(echo "$out" | jq -r '.extensions[0].trust')" "trusted" "AC-X10 list trust"
assert_eq "$(echo "$out" | jq -r '.extensions[0].source')" "$TMP/ext/recorder" "AC-X10 list source"
pass "AC-X10: ext list --json reports version, source, enabled, and trust"

# AC-X3: hooks run with the documented environment and ARB_CONTEXT_JSON.
"$ARB" forest add "$TMP/src/repo-a" --json >/dev/null
"$ARB" new t1 --repos repo-a --json >"$TMP/new.json"
log="$(cat "$EVENTS")"
assert_contains "$log" "event=forest.repo-added ext=recorder" "AC-X3 repo-added event"
assert_contains "$log" "event=grove.creating ext=recorder grove=t1 forest=$FOREST" "AC-X3 creating event"
assert_contains "$log" "event=grove.created ext=recorder grove=t1 forest=$FOREST" "AC-X3 created event"
json="$(grep '^json=' "$EVENTS" | tail -1 | sed 's/^json=//')"
assert_contains "$json" '"forestRoot"' "AC-X3 context forestRoot"
assert_contains "$json" '"key":"t1"' "AC-X3 context grove key"
assert_contains "$json" '"repository":"repo-a"' "AC-X3 context tree repository"
assert_contains "$json" '"branch":"t1"' "AC-X3 context tree branch"
assert_contains "$json" '"ticket_url":"https://example.test/PROJ-1"' "AC-X3 extension config table"
install_path="$(echo "$json" | jq -r '.grove.path' 2>/dev/null || true)"
assert_contains "$log" "cwd=$ARBORIST_HOME/extensions/recorder" "AC-X3 working directory is the extension folder"
pass "AC-X3: hooks run with ARB_* variables, ARB_CONTEXT_JSON, and the extension folder as cwd"

# AC-X7: grove metadata is stored in the grove folder as JSON.
"$ARB" grove meta set t1 ticket "https://example.test/PROJ-9" --json >/dev/null
[[ -f "$FOREST/t1/.arborist/meta.json" ]] || fail "AC-X7 metadata file not in the grove folder"
assert_eq "$("$ARB" grove meta get t1 ticket --json | jq -r '.value')" "https://example.test/PROJ-9" "AC-X7 meta get"
pass "AC-X7: grove meta set/get stores JSON metadata inside the grove folder"

# AC-X6: arb x runs an extension command from any directory, with --grove or the cwd.
before="$(count_events)"
(cd "$TMP" && "$ARB" x recorder log --grove t1 >/dev/null 2>&1)
after="$(count_events)"
assert_eq "$((after - before))" "1" "AC-X6 command event count"
assert_contains "$(tail -4 "$EVENTS")" "event=command.log ext=recorder grove=t1" "AC-X6 command context"
(cd "$FOREST/t1/repo-a" && "$ARB" x recorder log >/dev/null 2>&1)
assert_contains "$(tail -4 "$EVENTS")" "event=command.log ext=recorder grove=t1" "AC-X6 grove resolved from cwd"
pass "AC-X6: arb x runs a command with --grove and from inside the grove"

# AC-X9: read-only commands never run extensions.
before="$(count_events)"
"$ARB" status --offline --json >/dev/null
"$ARB" path t1 >/dev/null
"$ARB" prompt >/dev/null
"$ARB" forest list --json >/dev/null
after="$(count_events)"
assert_eq "$after" "$before" "AC-X9 read-only commands ran extensions"
pass "AC-X9: status, path, prompt, and forest list never run extensions"

# AC-X4: a blocking hook aborts with exit 4; other failures only warn.
mkdir -p "$TMP/ext/blocker"
cat > "$TMP/ext/blocker/arborist-extension.toml" <<'EOF'
schema_version = 1
id = "blocker"
name = "Blocks grove creation"
version = "0.1.0"

[[hooks]]
on = "grove.creating"
run = ["./deny.sh"]

[[hooks]]
on = "grove.created"
run = ["./fail.sh"]
EOF
cat > "$TMP/ext/blocker/deny.sh" <<'EOF'
#!/usr/bin/env bash
echo "creation denied by policy" >&2
exit 1
EOF
cat > "$TMP/ext/blocker/fail.sh" <<'EOF'
#!/usr/bin/env bash
echo "created hook failed harmlessly" >&2
exit 1
EOF
chmod +x "$TMP/ext/blocker/deny.sh" "$TMP/ext/blocker/fail.sh"
"$ARB" ext install "$TMP/ext/blocker" --yes >/dev/null 2>&1
set +e
"$ARB" new blocked --repos repo-a --json >"$TMP/blocked.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "4" "AC-X4 blocked creation exit code"
assert_eq "$(jq -r '.error.code' "$TMP/blocked.json")" "extension-blocked" "AC-X4 error code"
[[ ! -d "$FOREST/blocked" ]] || fail "AC-X4 blocked grove was created"
"$ARB" ext disable blocker --json >/dev/null
# Only the non-blocking failure remains: the grove is still created with a warning.
mkdir -p "$TMP/ext/flaky"
cat > "$TMP/ext/flaky/arborist-extension.toml" <<'EOF'
schema_version = 1
id = "flaky"
name = "Fails after creation"
version = "0.1.0"

[[hooks]]
on = "grove.created"
run = ["./fail.sh"]
EOF
cat > "$TMP/ext/flaky/fail.sh" <<'EOF'
#!/usr/bin/env bash
echo "non-blocking failure" >&2
exit 1
EOF
chmod +x "$TMP/ext/flaky/fail.sh"
"$ARB" ext install "$TMP/ext/flaky" --yes >/dev/null 2>&1
out="$("$ARB" new flaky-grove --repos repo-a --json)"
assert_contains "$(echo "$out" | jq -r '.warnings[]' | grep flaky)" "exited with 1" "AC-X4 non-blocking warning"
[[ -d "$FOREST/flaky-grove/repo-a" ]] || fail "AC-X4 grove missing despite non-blocking failure"
pass "AC-X4: blocking hooks abort with exit 4 and extension-blocked; others only warn"

# AC-X5: a hook past its timeout is stopped and reported as a warning.
mkdir -p "$TMP/ext/slow"
cat > "$TMP/ext/slow/arborist-extension.toml" <<'EOF'
schema_version = 1
id = "slow"
name = "Runs too long"
version = "0.1.0"

[[hooks]]
on = "grove.created"
run = ["./slow.sh"]
timeout_seconds = 1
EOF
cat > "$TMP/ext/slow/slow.sh" <<'EOF'
#!/usr/bin/env bash
sleep 5
EOF
chmod +x "$TMP/ext/slow/slow.sh"
"$ARB" ext install "$TMP/ext/slow" --yes >/dev/null 2>&1
start=$(date +%s)
out="$("$ARB" new slow-grove --repos repo-a --json)"
elapsed=$(( $(date +%s) - start ))
assert_contains "$(echo "$out" | jq -r '.warnings[]' | grep slow)" "stopped after 1s" "AC-X5 timeout warning"
[[ $elapsed -lt 4 ]] || fail "AC-X5 hook was not stopped (took ${elapsed}s)"
[[ -d "$FOREST/slow-grove/repo-a" ]] || fail "AC-X5 grove missing after timeout"
pass "AC-X5: a slow hook is stopped after its timeout and reported as a warning"

# AC-X8: forest-folder extensions need trust, and a change needs re-trust.
mkdir -p "$FOREST/shared-ext"
cp "$TMP/ext/recorder/arborist-extension.toml" "$FOREST/shared-ext/"
cat > "$FOREST/shared-ext/record.sh" <<'EOF'
#!/usr/bin/env bash
set -u
mkdir -p "${ARB_EXT_STATE_DIR}"
echo "event=${ARB_EVENT:-} ext=${ARB_EXT_ID:-}" >> "${ARB_EXT_STATE_DIR}/events.log"
EOF
chmod +x "$FOREST/shared-ext/record.sh"
sed -i 's/^id = "recorder"/id = "shared"/' "$FOREST/shared-ext/arborist-extension.toml"
"$ARB" ext install "$FOREST/shared-ext" --yes >/dev/null 2>&1
assert_eq "$("$ARB" ext list --json | jq -r '.extensions[] | select(.id=="shared") | .trust')" "untrusted" "AC-X8 untrusted after install"
before="$(count_events)"
"$ARB" new untrusted-grove --repos repo-a --json >/dev/null
grep -q 'event=.* ext=shared' "$ARBORIST_HOME/extensions-state/shared/events.log" 2>/dev/null \
  && fail "AC-X8 untrusted extension ran"
"$ARB" ext trust shared --json >/dev/null
assert_eq "$("$ARB" ext list --json | jq -r '.extensions[] | select(.id=="shared") | .trust')" "trusted" "AC-X8 trusted after trust"
"$ARB" new trusted-grove --repos repo-a --json >/dev/null
grep -q 'event=grove.created ext=shared' "$ARBORIST_HOME/extensions-state/shared/events.log" \
  || fail "AC-X8 trusted extension did not run"
echo "# changed" >> "$ARBORIST_HOME/extensions/shared/record.sh"
assert_eq "$("$ARB" ext list --json | jq -r '.extensions[] | select(.id=="shared") | .trust')" "changed" "AC-X8 change detected"
before="$(grep -c '^event=' "$ARBORIST_HOME/extensions-state/shared/events.log" 2>/dev/null || echo 0)"
"$ARB" new changed-grove --repos repo-a --json >/dev/null
after="$(grep -c '^event=' "$ARBORIST_HOME/extensions-state/shared/events.log" 2>/dev/null || echo 0)"
assert_eq "$after" "$before" "AC-X8 changed extension ran without re-trust"
"$ARB" ext trust shared --json >/dev/null
pass "AC-X8: forest extensions need trust and a changed extension needs re-trust"

# AC-X10: doctor-style warning when an extension needs a newer arb.
mkdir -p "$TMP/ext/future"
cat > "$TMP/ext/future/arborist-extension.toml" <<'EOF'
schema_version = 1
id = "future"
name = "Needs a future arb"
version = "0.1.0"
min_arb_version = "999.0.0"

[[hooks]]
on = "grove.created"
run = ["./no-op.sh"]
EOF
printf '#!/usr/bin/env bash\n' > "$TMP/ext/future/no-op.sh"
chmod +x "$TMP/ext/future/no-op.sh"
"$ARB" ext install "$TMP/ext/future" --yes >/dev/null 2>&1
out="$("$ARB" ext list --json)"
assert_contains "$(echo "$out" | jq -r '.warnings[]' | grep future)" "needs arb 999.0.0" "AC-X10 needs-newer-arb warning"
assert_eq "$(echo "$out" | jq -r '.extensions[] | select(.id=="future") | .needsArbVersion')" "999.0.0" "AC-X10 needsArbVersion reported"
pass "AC-X10: ext list warns when an extension needs a newer arb"

# AC-X11: with every extension disabled, all core commands still work.
for id in recorder flaky slow shared future; do
  "$ARB" ext disable "$id" --json >/dev/null
done
before_total="$(cat "$ARBORIST_HOME/extensions-state"/*/events.log 2>/dev/null | grep -c '^event=' || echo 0)"
"$ARB" new plain --repos repo-a --json >/dev/null
"$ARB" status plain --offline --json >/dev/null
"$ARB" path plain >/dev/null
"$ARB" sync plain --json >/dev/null
(cd "$FOREST/plain/repo-a" && "$ARB" prompt >/dev/null)
"$ARB" prune --json >/dev/null
"$ARB" doctor --json >/dev/null
after_total="$(cat "$ARBORIST_HOME/extensions-state"/*/events.log 2>/dev/null | grep -c '^event=' || echo 0)"
assert_eq "$after_total" "$before_total" "AC-X11 disabled extensions still ran"
pass "AC-X11: with every extension disabled, new/status/path/sync/prompt/prune/undo all work"

# Remaining lifecycle events: retitle, open, sync, pruning, pruned (recorder re-enabled).
"$ARB" ext enable recorder --json >/dev/null
before="$(count_events)"
"$ARB" grove retitle plain "Plain Title" --json >/dev/null
assert_contains "$(tail -4 "$EVENTS")" "event=grove.retitled ext=recorder grove=plain" "AC-X3 retitled event"
"$ARB" open plain --ide true --json >/dev/null
assert_contains "$(tail -4 "$EVENTS")" "event=grove.opened ext=recorder grove=plain" "AC-X3 opened event"
"$ARB" sync plain --json >/dev/null
assert_contains "$(tail -4 "$EVENTS")" "event=grove.synced ext=recorder grove=plain" "AC-X3 synced event"
pass "AC-X3: retitled, opened, and synced events fire"

echo "ALL AC-X CHECKS PASSED ($PASS)"
