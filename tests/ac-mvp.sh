#!/usr/bin/env bash
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
if [[ ! -x "$ARB" ]]; then
  echo "Missing AOT binary at $ARB; run dotnet publish first." >&2
  exit 1
fi

TMP="$(mktemp -d /tmp/opencode/arb-mvp.XXXXXX)"
trap 'rm -rf "$TMP"' EXIT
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
export PATH="$TMP/bin:$PATH"
mkdir -p "$TMP/bin"
ln -s "$(command -v git)" "$TMP/bin/git"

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
make_repo repo-b
make_repo repo-c
# origin points at the local bare mirror for offline fetch/push; provider remote supplies URL detection.
git -C "$TMP/src/repo-a" remote add provider "https://github.com/acme/repo-a.git"
git -C "$TMP/src/repo-b" remote add provider "https://gitlab.com/acme/repo-b.git"
git -C "$TMP/src/repo-c" remote add provider "https://dev.azure.com/acme/repo-c/_git/repo-c"

# AC-F3: init scan + registration
out="$("$ARB" init "$TMP/src" --yes --json)"
assert_eq "$(echo "$out" | jq -r '.found | length')" "3" "AC-F3 found count"
assert_eq "$(echo "$out" | jq -r '.registered | length')" "3" "AC-F3 registered count"
assert_eq "$(echo "$out" | jq -r '.registered[] | select(.name=="repo-a") | .provider')" "github" "AC-F2 github provider"
assert_eq "$(echo "$out" | jq -r '.registered[] | select(.name=="repo-b") | .provider')" "gitlab" "AC-F2 gitlab provider"
assert_eq "$(echo "$out" | jq -r '.registered[] | select(.name=="repo-c") | .provider')" "azure" "AC-F2 azure provider"
pass "AC-F3: init scan found and registered 3 repos with correct providers"

set +e
"$ARB" init "$TMP/src" </dev/null >/dev/null 2>"$TMP/init.err"
code=$?
set -e
assert_eq "$code" "2" "AC-F3 no-TTY exit"
assert_contains "$(cat "$TMP/init.err")" "--yes" "AC-F3 no-TTY hint"
pass "AC-F3: non-TTY init refuses to prompt and names --yes"

# AC-G1: create first grove
out="$("$ARB" new t90 "Ticket 90" --repos repo-a,repo-b --json)"
assert_eq "$(echo "$out" | jq -r '.schemaVersion')" "1" "AC-A1 schemaVersion"
tree="$FOREST/t90/repo-a"
[[ -d "$tree" && -d "$FOREST/t90/repo-b" ]] || fail "AC-G1 trees missing"
assert_eq "$(git -C "$tree" branch --show-current)" "t90" "AC-G1 branch name"
assert_eq "$(git -C "$tree" rev-parse HEAD)" "$(git -C "$TMP/src/repo-a" rev-parse main)" "AC-G1 created from default branch"
pass "AC-G1: arb new created worktrees on branch t90 from default branch"

# AC-G4 & AC-N9: duplicate key / normalized duplicate
set +e
"$ARB" new t90 "Again" --repos repo-a --json >"$TMP/dup.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "3" "AC-G4 exit code"
assert_eq "$(jq -r '.error.code' "$TMP/dup.json")" "grove-exists" "AC-G4 error code"
set +e
"$ARB" new T-090 --repos repo-a --json >"$TMP/norm.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "3" "AC-N9 exit code"
pass "AC-G4/AC-N9: duplicate and normalized-duplicate grove keys exit 3"

# AC-N6: a key is letters, digits, '.', '_', '-'; anything else is refused before anything is created
set +e
"$ARB" new "bad key" --repos repo-a --json >"$TMP/key-space.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "2" "AC-N6 space in key exit"
assert_eq "$(jq -r '.error.code' "$TMP/key-space.json")" "bad-usage" "AC-N6 space in key error code"
assert_contains "$(jq -r '.error.message' "$TMP/key-space.json")" "letters, digits" "AC-N6 charset message"
set +e
"$ARB" new "x/y" --repos repo-a --json >"$TMP/key-slash.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "2" "AC-N6 slash in key exit"
[[ ! -e "$FOREST/bad key" && ! -e "$FOREST/x" ]] || fail "AC-N6 invalid key created a folder"
"$ARB" new feat.fix_retry-2 --repos repo-a --json >/dev/null
[[ -d "$FOREST/feat.fix_retry-2/repo-a" ]] || fail "AC-N6 full-charset key refused"
pass "AC-N6: invalid keys exit 2 with the charset message; '.', '_', '-' all work"

# AC-N1/N7/N8/N11/N12
p="$("$ARB" path T-90 2>"$TMP/path.err")"
assert_eq "$p" "$FOREST/t90" "AC-N7 normalized resolution"
assert_eq "$(cat "$TMP/path.err")" "" "AC-N1 clean stderr"
assert_eq "$("$ARB" path "$FOREST/t90/repo-a")" "$FOREST/t90/repo-a" "AC-N12 absolute tree path"
assert_eq "$(cd "$FOREST/t90/repo-a" && "$ARB" path .)" "$FOREST/t90/repo-a" "AC-N12 relative tree path"
assert_eq "$(cd "$FOREST/t90/repo-a" && "$ARB" path ..)" "$FOREST/t90" "AC-N12 relative grove path"
assert_eq "$(cd "$TMP" && "$ARB" path t90)" "$FOREST/t90" "AC-N11 outside git repo"
set +e
"$ARB" path t9 >/dev/null 2>&1
code=$?
set -e
assert_eq "$code" "7" "AC-N8 digit run must match in full"
pass "AC-N1/N7/N8/N11/N12: path output, normalized keys, digit safety, cwd-independent resolution"

# AC-N12: resolution also works when the forest root is recorded through a symlink
# (macOS TMPDIR: /var/folders vs the physical /private/var/folders).
ln -s "$FOREST" "$TMP/forest-link"
sed -i "s|root = \"$FOREST\"|root = \"$TMP/forest-link\"|" "$ARBORIST_HOME/config.toml"
assert_eq "$(cd "$FOREST/t90/repo-a" && "$ARB" prompt)" "t90" "AC-N12 prompt from the physical path"
assert_eq "$(cd "$TMP/forest-link/t90/repo-a" && "$ARB" prompt)" "t90" "AC-N12 prompt through the symlink"
sed -i "s|root = \"$TMP/forest-link\"|root = \"$FOREST\"|" "$ARBORIST_HOME/config.toml"
pass "AC-N12: grove resolution works through a symlinked forest root"

# AC-N3: go -
"$ARB" new t91 --repos repo-a --json >/dev/null
assert_eq "$("$ARB" go t90)" "$FOREST/t90" "AC-N3 go t90"
assert_eq "$("$ARB" go t91)" "$FOREST/t91" "AC-N3 go t91"
assert_eq "$("$ARB" go -)" "$FOREST/t90" "AC-N3 go - returns previous"
assert_eq "$("$ARB" go -)" "$FOREST/t91" "AC-N3 go - toggles back"
pass "AC-N3: arb go - toggles between groves"

# AC-N4: a unique prefix resolves without a picker; a tie fails with exit 2 off a TTY
"$ARB" new fix-alpha --repos repo-a --json >/dev/null
"$ARB" new fix-beta --repos repo-a --json >/dev/null
assert_eq "$("$ARB" path fix-a)" "$FOREST/fix-alpha" "AC-N4 unique prefix resolves"
set +e
"$ARB" path fix --json >"$TMP/amb.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "2" "AC-N4 ambiguous exit code"
assert_eq "$(jq -r '.error.code' "$TMP/amb.json")" "ambiguous-match" "AC-N4 error code"
assert_contains "$(jq -r '.error.message' "$TMP/amb.json")" "fix-alpha, fix-beta" "AC-N4 message names the candidates"
pass "AC-N4: unique prefix resolves; ambiguous prefix exits 2 naming the candidates"

# AC-N5: shell init scripts for all shells with completion
for shell in bash zsh fish pwsh; do
  script="$("$ARB" init "$shell")"
  assert_contains "$script" "arb" "AC-N5 $shell wrapper"
  [[ "$script" =~ complete|compdef|Register-ArgumentCompleter ]] || fail "AC-N5 $shell completion"
done
pass "AC-N5: shell init scripts for bash, zsh, fish, pwsh include completions"

# AC-G2: rollback on failure (unknown repo in --repos)
set +e
"$ARB" new rollback --repos repo-a,does-not-exist --json >"$TMP/rb.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "7" "AC-G2 missing repo exit"
[[ ! -d "$FOREST/rollback" ]] || fail "AC-G2 rollback left folder behind"
pass "AC-G2: failed arb new leaves no folder or worktree behind"

# AC-G1: a shell-split --repos list ("--repos a, b") is refused, not silently
# turned into repos=[a] with slug "b" (regression: themes --repos shortnr, shortnr-themes)
set +e
"$ARB" new split --repos repo-a, repo-b --json >"$TMP/split.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "2" "AC-G1 split list exit code"
assert_eq "$(jq -r '.error.code' "$TMP/split.json")" "bad-usage" "AC-G1 split list error code"
assert_contains "$(jq -r '.error.message' "$TMP/split.json")" "--repos repo-a,repo-b" "AC-G1 split list fix-it form"
[[ ! -d "$FOREST/split" ]] || fail "AC-G1 split list must not create a grove"
"$ARB" new spaced --repos "repo-a, repo-b" --json >/dev/null
[[ -d "$FOREST/spaced/repo-a" && -d "$FOREST/spaced/repo-b" ]] || fail "AC-G1 quoted list with spaces must work"
pass "AC-G1: shell-split --repos refused with exit 2 and the one-argument form; quoted spaced list still works"

# AC-G5: grove add / remove and dirty-tree safety
"$ARB" new solo --repos repo-a --json >/dev/null
"$ARB" grove add solo repo-b --json >/dev/null
[[ -d "$FOREST/solo/repo-b" ]] || fail "AC-G5 grove add failed"
"$ARB" grove remove solo repo-b --json >/dev/null
[[ ! -d "$FOREST/solo/repo-b" ]] || fail "AC-G5 grove remove failed"
git -C "$FOREST/solo/repo-a" branch solo >/dev/null 2>&1 || true
echo "dirty" >> "$FOREST/solo/repo-a/README.md"
set +e
"$ARB" grove remove solo repo-a --json >"$TMP/dirty.json" 2>/dev/null
code=$?
set -e
assert_eq "$code" "4" "AC-Q2 dirty refusal exit"
assert_eq "$(jq -r '.error.code' "$TMP/dirty.json")" "dirty-tree" "AC-Q2 error code"
"$ARB" grove remove solo repo-a --force --json >/dev/null
[[ ! -d "$FOREST/solo/repo-a" ]] || fail "AC-Q2 --force removal failed"
pass "AC-G5/AC-Q2: grove add/remove and dirty-tree refusal unless --force"

# AC-F5: moving/deleting a registered repository on disk
mv "$TMP/src/repo-c" "$TMP/src/repo-c-moved"
out="$("$ARB" status --json --offline)"
assert_eq "$out" "$out" "AC-F5 status ran"
assert_contains "$(echo "$out" | jq -r '.warnings[]')" "Registered repository 'repo-c' is missing" "AC-F5 missing repo warning"
mv "$TMP/src/repo-c-moved" "$TMP/src/repo-c"
pass "AC-F5: status reports missing registered repository without crashing"

# AC-S1/S2/S3/S4: status contents, 30-tree performance, prompt speed
out="$(python3 - "$ARB" <<'PY'
import json, subprocess, sys, time
t0 = time.monotonic()
r = subprocess.run([sys.argv[1], "status", "--json", "--offline"], capture_output=True, text=True)
elapsed = (time.monotonic() - t0) * 1000
assert r.returncode == 0, r.stderr
d = json.loads(r.stdout)
assert d["schemaVersion"] == 1
groves = d["groves"]
assert len(groves) >= 3
t90 = next(g for g in groves if g["name"] == "t90")
tree = next(t for t in t90["trees"] if t["repo"] == "repo-a")
assert tree["branch"] == "t90"
assert "ahead" in tree and "behind" in tree and "dirtyFiles" in tree
assert "pruneCandidate" in tree
print(f"{elapsed:.0f}")
PY
)"
python3 -c 'import sys; ms=float(sys.argv[1]); assert ms < 1000, f"status took {ms}ms"' "$out"
echo "status (3 groves, 5 trees): ${out} ms"

# Build 10 groves x 3 trees = 30 trees for AC-S2
for i in $(seq 1 10); do
  "$ARB" new "perf-$i" --repos repo-a,repo-b,repo-c --json >/dev/null
done
elapsed="$(python3 - "$ARB" <<'PY'
import json, subprocess, sys, time
t0 = time.monotonic()
r = subprocess.run([sys.argv[1], "status", "--json", "--offline"], capture_output=True, text=True)
elapsed = (time.monotonic() - t0) * 1000
assert r.returncode == 0, r.stderr
d = json.loads(r.stdout)
n = sum(len(g["trees"]) for g in d["groves"])
assert n >= 30, n
print(f"{elapsed:.0f}")
PY
)"
python3 -c 'import sys; ms=float(sys.argv[1]); assert ms < 1000, f"AC-S2 status took {ms}ms"' "$elapsed"
echo "status (>=30 trees): ${elapsed} ms"
pass "AC-S1/S2/S3: status JSON contract and 30-tree render in ${elapsed} ms"

elapsed="$(python3 - "$ARB" "$FOREST/t90" <<'PY'
import subprocess, sys, time
t0 = time.monotonic()
r = subprocess.run([sys.argv[1], "prompt"], cwd=sys.argv[2], capture_output=True, text=True)
elapsed = (time.monotonic() - t0) * 1000
assert r.returncode == 0 and r.stdout.strip().startswith("t90"), (r.returncode, r.stdout, r.stderr)
print(f"{elapsed:.0f}")
PY
)"
python3 -c 'import sys; ms=float(sys.argv[1]); assert ms < 50, f"AC-S4 prompt took {ms}ms"' "$elapsed"
assert_eq "$(cd "$TMP" && "$ARB" prompt)" "" "AC-S4 nothing outside grove"
pass "AC-S4: arb prompt in ${elapsed} ms and empty outside a grove"

# AC-P1/P3/P4/P5: prune dry-run, apply, undo
"$ARB" new prunable --repos repo-a,repo-b --json >/dev/null
for r in repo-a repo-b; do
  echo "work" >> "$FOREST/prunable/$r/README.md"
  git -C "$FOREST/prunable/$r" add README.md
  git -C "$FOREST/prunable/$r" commit -qm "work $r"
  git -C "$TMP/src/$r" merge -q --no-ff prunable -m "merge prunable"
  git -C "$TMP/src/$r" push -q origin main
done
out="$("$ARB" prune --json)"
assert_eq "$(echo "$out" | jq -r '.dryRun')" "true" "AC-P1 dryRun default"
assert_eq "$(echo "$out" | jq -r '[.candidates[] | select(.grove=="prunable")] | length')" "2" "AC-P1 candidates"
assert_eq "$(echo "$out" | jq -r '[.candidates[] | select(.grove=="prunable")][0].reason')" "merged" "AC-P1 merged reason"
assert_eq "$(echo "$out" | jq -r '[.candidates[] | select(.grove=="prunable")][0].safe')" "true" "AC-P1 safe"
pass "AC-P1: prune dry run lists merged candidates and reasons"

"$ARB" prune --apply --yes --json >"$TMP/prune.json"
assert_contains "$(jq -r '.removed[]' "$TMP/prune.json")" "prunable/repo-a" "AC-P3 removed repo-a"
[[ ! -d "$FOREST/prunable" ]] || fail "AC-P3 grove folder should be removed"
"$ARB" undo --json >/dev/null
[[ -d "$FOREST/prunable/repo-a" && -d "$FOREST/prunable/repo-b" ]] || fail "AC-P5 undo failed"
out="$("$ARB" status prunable --json --offline)"
assert_eq "$(echo "$out" | jq -r '.groves[0].state')" "active" "AC-P5 restored active"
pass "AC-P3/AC-P5: prune --apply removed all trees and undo restored them"

# AC-P2/P3: partial grove left intact when one tree is dirty
echo "dirty" >> "$FOREST/prunable/repo-a/README.md"
"$ARB" prune --apply --yes --json >"$TMP/partial.json"
assert_contains "$(jq -r '.skipped[].why' "$TMP/partial.json")" "uncommitted" "AC-P2 skip reason"
assert_contains "$(jq -r '.partial[]' "$TMP/partial.json")" "prunable" "AC-P3 partial grove"
[[ -d "$FOREST/prunable/repo-b" ]] || fail "AC-P3 partial grove must stay intact"
git -C "$FOREST/prunable/repo-a" checkout -q -- README.md
pass "AC-P2/AC-P3: dirty tree skipped and partial grove left intact"

# AC-P6: merged branch with extra local commits is unsafe unless --force-local-commits
echo "extra" >> "$FOREST/prunable/repo-a/README.md"
git -C "$FOREST/prunable/repo-a" add README.md
git -C "$FOREST/prunable/repo-a" commit -qm "extra local commit"
"$ARB" prune --json >"$TMP/unsafe.json"
assert_eq "$(jq -r '[.candidates[] | select(.grove=="prunable" and .repo=="repo-a")][0].reason' "$TMP/unsafe.json")" "unsafe" "AC-P6 unsafe reason"
"$ARB" prune --apply --yes --json >"$TMP/unsafe-apply.json"
assert_eq "$(jq -r '[.skipped[] | select(.grove=="prunable" and .repo=="repo-a")] | length' "$TMP/unsafe-apply.json")" "1" "AC-P6 unsafe skipped"
[[ -d "$FOREST/prunable/repo-a" ]] || fail "AC-P6 unsafe tree removed without --force-local-commits"
pass "AC-P6: merged PR with local commits listed unsafe and skipped"

# AC-P4: --keep-branch removes worktrees and keeps the local branches, so undo can restore
"$ARB" new keeper --repos repo-a,repo-b --json >/dev/null
for r in repo-a repo-b; do
  echo "keep" >> "$FOREST/keeper/$r/README.md"
  git -C "$FOREST/keeper/$r" add README.md
  git -C "$FOREST/keeper/$r" commit -qm "keeper $r"
  git -C "$TMP/src/$r" merge -q --no-ff keeper -m "merge keeper"
  git -C "$TMP/src/$r" push -q origin main
done
"$ARB" prune --apply --keep-branch --yes --json >"$TMP/keep.json"
assert_contains "$(jq -r '.removed[]' "$TMP/keep.json")" "keeper/repo-a" "AC-P4 worktree removed"
[[ ! -d "$FOREST/keeper" ]] || fail "AC-P4 grove folder should be removed"
git -C "$TMP/src/repo-a" show-ref --verify --quiet refs/heads/keeper || fail "AC-P4 branch must stay in repo-a"
git -C "$TMP/src/repo-b" show-ref --verify --quiet refs/heads/keeper || fail "AC-P4 branch must stay in repo-b"
"$ARB" undo --json >"$TMP/keep-undo.json"
[[ -d "$FOREST/keeper/repo-a" && -d "$FOREST/keeper/repo-b" ]] || fail "AC-P5 undo after keep-branch"
assert_eq "$(git -C "$FOREST/keeper/repo-a" branch --show-current)" "keeper" "AC-P5 undo restored the kept branch"
pass "AC-P4: --keep-branch keeps local branches, so arb undo restores the trees"

# AC-D1: sync fetches and fast-forwards
"$ARB" new sg1 --repos repo-a --json >/dev/null
git -C "$TMP/src/repo-a" pull -q --ff-only
echo "upstream change" >> "$TMP/src/repo-a/README.md"
git -C "$TMP/src/repo-a" commit -qam "upstream change"
git -C "$TMP/src/repo-a" push -q origin main
out="$("$ARB" sync sg1 --json)"
assert_eq "$(echo "$out" | jq -r '.diverged | length')" "0" "AC-D1 no divergence"
assert_eq "$(git -C "$FOREST/sg1/repo-a" rev-parse HEAD)" "$(git -C "$TMP/src/repo-a" rev-parse main)" "AC-D1 fast-forwarded"
pass "AC-D1: sync fetched and fast-forwarded tree to upstream"

# AC-D1 diverged & AC-D2 rebase --abort / --continue
echo "local work" >> "$FOREST/sg1/repo-a/README.md"
git -C "$FOREST/sg1/repo-a" commit -qam "local work"
echo "upstream work" >> "$TMP/src/repo-a/README.md"
git -C "$TMP/src/repo-a" commit -qam "upstream work"
git -C "$TMP/src/repo-a" push -q origin main
set +e
"$ARB" sync sg1 --json >"$TMP/diverged.json"
code=$?
set -e
assert_eq "$code" "5" "AC-D1 diverged exit code"
assert_contains "$(jq -r '.warnings[]' "$TMP/diverged.json")" "arb rebase sg1" "AC-D1 rebase hint"
pass "AC-D1: diverged tree reported with path and arb rebase command"

# Conflict: both sides edit the same line
printf 'conflict-base\n' > "$TMP/src/repo-a/CONFLICT.txt"
git -C "$TMP/src/repo-a" add CONFLICT.txt
git -C "$TMP/src/repo-a" commit -qm "add conflict file"
git -C "$TMP/src/repo-a" push -q origin main
"$ARB" sync sg1 --json >/dev/null || true
git -C "$FOREST/sg1/repo-a" reset -q --hard origin/main
printf 'local-change\n' > "$FOREST/sg1/repo-a/CONFLICT.txt"
git -C "$FOREST/sg1/repo-a" add CONFLICT.txt
git -C "$FOREST/sg1/repo-a" commit -qm "local conflict"
printf 'remote-change\n' > "$TMP/src/repo-a/CONFLICT.txt"
git -C "$TMP/src/repo-a" commit -qam "remote conflict"
git -C "$TMP/src/repo-a" push -q origin main
before="$(git -C "$FOREST/sg1/repo-a" rev-parse HEAD)"
set +e
"$ARB" rebase sg1 --json >"$TMP/conflict.json"
code=$?
set -e
assert_eq "$code" "5" "AC-D2 conflict exit code"
assert_contains "$(jq -r '.warnings[]' "$TMP/conflict.json")" "CONFLICT.txt" "AC-D2 conflicted file listed"
assert_contains "$(jq -r '.warnings[]' "$TMP/conflict.json")" "$FOREST/sg1/repo-a" "AC-D2 tree path listed"
"$ARB" rebase sg1 --abort --json >/dev/null
assert_eq "$(git -C "$FOREST/sg1/repo-a" rev-parse HEAD)" "$before" "AC-D2 abort restored HEAD"
# Rebase again, resolve, continue
set +e
"$ARB" rebase sg1 --json >/dev/null
set -e
printf 'resolved\n' > "$FOREST/sg1/repo-a/CONFLICT.txt"
git -C "$FOREST/sg1/repo-a" add CONFLICT.txt
"$ARB" rebase sg1 --continue --json >/dev/null
[[ "$(git -C "$FOREST/sg1/repo-a" status --porcelain)" == "" ]] || fail "AC-D2 continue left dirty tree"
pass "AC-D2: rebase conflict listing, --abort, and --continue"

# AC-O1/O2: workspace file in grove folder, not inside repos
"$ARB" open sg1 --dry-run --json >"$TMP/open.json"
ws="$FOREST/sg1/sg1.code-workspace"
[[ -f "$ws" ]] || fail "AC-O1 workspace file missing"
assert_contains "$(cat "$ws")" "$FOREST/sg1/repo-a" "AC-O1 workspace lists trees"
assert_eq "$(git -C "$FOREST/sg1/repo-a" status --porcelain)" "" "AC-O2 tree status clean"
pass "AC-O1/AC-O2: generated .code-workspace in grove folder only"

# AC-A3/A3/doctor: skill install + doctor
"$ARB" skill install --json >/dev/null
[[ -f "$HOME/.claude/skills/arborist/SKILL.md" && -f "$HOME/.claude/skills/arborist/reference.md" ]] || fail "AC-A3 skill files missing"
assert_contains "$(cat "$HOME/.claude/skills/arborist/SKILL.md")" "arb-version: 1.0.0" "AC-A3 version stamp"
"$ARB" doctor --json >"$TMP/doctor.json"
assert_eq "$(jq -r '.schemaVersion' "$TMP/doctor.json")" "1" "AC-Q5 doctor JSON"
assert_contains "$(jq -r '.message' "$TMP/doctor.json")" "git version" "AC-Q5 git version reported"
pass "AC-A3/AC-Q5: skill install and doctor"

# AC-A4: --summarize-cmd
summary="$("$ARB" status sg1 --summarize-cmd 'wc -l')"
[[ "$summary" =~ ^[0-9]+$ ]] || fail "AC-A4 summarize output: $summary"
pass "AC-A4: --summarize-cmd piped status text"

# AC-N13: retitle with folder_slug renames folder and regenerates workspace
sed -i 's/folder_slug = false/folder_slug = true/' "$ARBORIST_HOME/config.toml"
"$ARB" new n13 "Old Title" --repos repo-a --json >/dev/null
"$ARB" open n13 --dry-run --json >/dev/null
old_ws="$FOREST/n13-Old-Title/n13-Old-Title.code-workspace"
[[ -f "$old_ws" ]] || fail "AC-N13 initial workspace missing"
out="$("$ARB" grove retitle n13 "New Title" --json)"
assert_contains "$(echo "$out" | jq -r '.warnings[]')" "IDE has the old folder open" "AC-N13 IDE warning"
new_ws="$FOREST/n13-New-Title/n13-New-Title.code-workspace"
[[ -f "$new_ws" && ! -f "$old_ws" ]] || fail "AC-N13 workspace file not renamed"
assert_contains "$(cat "$new_ws")" "$FOREST/n13-New-Title/repo-a" "AC-N13 workspace paths updated"
pass "AC-N13: retitle renamed folder and regenerated workspace paths"
sed -i 's/folder_slug = true/folder_slug = false/' "$ARBORIST_HOME/config.toml"

# AC-N10: folder_slug on at creation time: folders <key>-<slug>, {slug} fills the branch
# pattern, the slug shows in --json, and the key alone still resolves. A spaced slug
# normalizes to dashes in the branch too: git forbids spaces in ref names.
sed -i 's/folder_slug = false/folder_slug = true/; s/branch_pattern = "{key}"/branch_pattern = "{key}-{slug}"/' "$ARBORIST_HOME/config.toml"
"$ARB" new n10 "Retry Backoff" --repos repo-a --json >/dev/null
[[ -d "$FOREST/n10-Retry-Backoff/repo-a" ]] || fail "AC-N10 folder named <key>-<slug>"
assert_eq "$(git -C "$FOREST/n10-Retry-Backoff/repo-a" branch --show-current)" "n10-Retry-Backoff" "AC-N10 {slug} branch pattern, spaces dashed"
out="$("$ARB" status n10 --json --offline)"
assert_eq "$(echo "$out" | jq -r '.groves[0].slug')" "Retry Backoff" "AC-N10 raw slug in --json"
assert_eq "$(echo "$out" | jq -r '.groves[0].trees[0].branch')" "n10-Retry-Backoff" "AC-N10 normalized branch in --json"
assert_eq "$(cd "$FOREST/n10-Retry-Backoff/repo-a" && "$ARB" prompt)" "n10" "AC-N10 prompt shows the key"
assert_eq "$("$ARB" path n10)" "$FOREST/n10-Retry-Backoff" "AC-N10 key resolves to the slug folder"
sed -i 's/folder_slug = true/folder_slug = false/; s/branch_pattern = "{key}-{slug}"/branch_pattern = "{key}"/' "$ARBORIST_HOME/config.toml"
pass "AC-N10: folder_slug names folders <key>-<slug>, {slug} fills the branch pattern, key resolution unchanged"

# AC-Q4: rebuild after losing forest.json
cp "$ARBORIST_HOME/forest.json" "$TMP/forest.json.bak"
rm "$ARBORIST_HOME/forest.json"
"$ARB" forest rebuild --json >"$TMP/rebuild.json"
assert_contains "$(jq -r '.message' "$TMP/rebuild.json")" "grove" "AC-Q4 rebuild message"
[[ -s "$ARBORIST_HOME/forest.json" ]] || fail "AC-Q4 forest.json not recreated"
pass "AC-Q4: forest rebuild reconstructed state from disk"

# AC-Q1: cold start under 100ms (AOT)
elapsed="$(python3 - "$ARB" <<'PY'
import subprocess, sys, time
t0 = time.monotonic()
r = subprocess.run([sys.argv[1], "prompt"], capture_output=True, text=True)
elapsed = (time.monotonic() - t0) * 1000
assert r.returncode == 0
print(f"{elapsed:.0f}")
PY
)"
python3 -c 'import sys; ms=float(sys.argv[1]); assert ms < 100, f"AC-Q1 cold start {ms}ms"' "$elapsed"
pass "AC-Q1: AOT cold start in ${elapsed} ms"

echo "ALL MVP CHECKS PASSED ($PASS groups)"
