#!/usr/bin/env bash
# Smoke test for AC-F1 (arb forest add) plus the provider/duplicate rules on the same command.
set -euo pipefail

# Never touch the real desktop, editor, or herdr session.
[[ -n "${ARB_SANDBOX:-}" ]] || exec "$(dirname "${BASH_SOURCE[0]}")/sandbox.sh" run bash "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")" "$@"

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
WORK="$(mktemp -d /tmp/opencode/arb-ac-f1.XXXXXX)"
trap 'rm -rf "$WORK"' EXIT

export ARBORIST_HOME="$WORK/config"
# Keep arb's optional herdr integration inert in these suites (AC-H8): the named
# session never has a server, so auto mode silently skips every herdr call.
export HERDR_SESSION="${HERDR_SESSION:-arb-ac-off}"
export HOME="$WORK/home"
export XDG_CONFIG_HOME="$WORK/xdg"
mkdir -p "$HOME" "$XDG_CONFIG_HOME"
unset GIT_DIR GIT_WORK_TREE

git_init() {
    local dir="$1" branch="$2"
    mkdir -p "$dir"
    git -C "$dir" init -q -b "$branch"
    git -C "$dir" -c user.name=Test -c user.email=test@example.com commit -q --allow-empty -m init
}

fail() { echo "FAIL: $*" >&2; exit 1; }
check_json() { jq -e "$1" <<<"$2" >/dev/null || fail "JSON assertion failed: $1 (got: $2)"; }

# 1. A normal clone with origin/HEAD set (no network calls during add).
git_init "$WORK/bare.git" main
git -C "$WORK/bare.git" config --bool core.bare true
git clone -q "$WORK/bare.git" "$WORK/shared-lib"
git -C "$WORK/shared-lib" symbolic-ref refs/remotes/origin/HEAD refs/remotes/origin/main
git -C "$WORK/shared-lib" remote set-url origin "https://github.com/example/shared-lib.git"

START_MS="$(date +%s%3N)"
OUT="$("$ARB" forest add "$WORK/shared-lib" --json 2>"$WORK/stderr")"
ELAPSED_MS="$(( $(date +%s%3N) - START_MS ))"
check_json '.schemaVersion == 1 and .added == true and .repo.name == "shared-lib"
    and .repo.defaultBranch == "main" and .repo.provider == "github"
    and .repo.path == "'"$WORK"'/shared-lib" and (.warnings | length == 0)' "$OUT"
[ "$ELAPSED_MS" -lt 2000 ] || fail "local add took ${ELAPSED_MS} ms (> 2000 ms)"
[ ! -s "$WORK/stderr" ] || fail "--json unexpectedly wrote to stderr"
echo "PASS AC-F1: registered local repo (default branch main, provider github) in ${ELAPSED_MS} ms"

# 2. Duplicate add is a no-op that reports the existing entry and exits 0 (AC-F4).
BEFORE="$(sha256sum "$ARBORIST_HOME/forest.json")"
OUT="$("$ARB" forest add "$WORK/shared-lib" --json 2>"$WORK/stderr")"
AFTER="$(sha256sum "$ARBORIST_HOME/forest.json")"
check_json '.schemaVersion == 1 and .added == false and .repo.name == "shared-lib"' "$OUT"
[ "$BEFORE" = "$AFTER" ] || fail "duplicate add modified forest.json"
HUMAN="$("$ARB" forest add "$WORK/shared-lib" 2>"$WORK/stderr")"
[ -z "$HUMAN" ] || fail "human mode wrote to stdout"
grep -q "already registered" "$WORK/stderr" || fail "expected duplicate message on stderr"
echo "PASS AC-F4: duplicate add is a no-op exit 0"

# 3. Local repo with no remote on master: fallback branch detection.
git_init "$WORK/orders-api" master
OUT="$("$ARB" forest add "$WORK/orders-api" --json)"
check_json '.added == true and .repo.name == "orders-api" and .repo.defaultBranch == "master"
    and .repo.provider == "none"' "$OUT"
echo "PASS AC-F1: default branch detected without origin/HEAD (master)"

# 4. Provider detection for other remotes and explicit overrides (AC-F2).
git_init "$WORK/billing-api" main
git -C "$WORK/billing-api" remote add origin "git@gitlab.com:team/billing-api.git"
OUT="$("$ARB" forest add "$WORK/billing-api" --json)"
check_json '.repo.provider == "gitlab" and .repo.defaultBranch == "main"' "$OUT"

git_init "$WORK/payments-api" main
git -C "$WORK/payments-api" remote add origin "https://dev.azure.com/acme/project/_git/payments-api"
OUT="$("$ARB" forest add "$WORK/payments-api" --json --name payments --provider none)"
check_json '.repo.name == "payments" and .repo.provider == "none"' "$OUT"
echo "PASS AC-F2: gitlab/azure detection and --name/--provider overrides"

# 5. URL registration detects default branch and derives a name.
OUT="$("$ARB" forest add "file://$WORK/bare.git" --json)"
check_json '.added == true and .repo.name == "bare" and .repo.defaultBranch == "main"
    and .repo.remote == "file://'"$WORK"'/bare.git" and .repo.provider == "none"' "$OUT"
echo "PASS AC-F1: git URL registration"

# 6. --dry-run does not write state.
git_init "$WORK/staging-api" main
BEFORE="$(sha256sum "$ARBORIST_HOME/forest.json")"
OUT="$("$ARB" forest add "$WORK/staging-api" --json --dry-run)" || fail "dry-run failed"
check_json '.added == false and .repo.name == "staging-api"' "$OUT"
AFTER="$(sha256sum "$ARBORIST_HOME/forest.json")"
[ "$BEFORE" = "$AFTER" ] || fail "dry-run modified forest.json"
echo "PASS: --dry-run leaves forest.json unchanged"

# 7. Error contract and stable exit codes.
set +e
OUT="$("$ARB" forest add "$WORK/not-a-repo" --json 2>"$WORK/stderr")"
CODE=$?
set -e
[ "$CODE" -eq 7 ] || fail "expected exit 7 for non-repo, got $CODE"
check_json '.schemaVersion == 1 and .error.code == "repo-missing" and (.error.hint | length > 0)' "$OUT"
[ ! -s "$WORK/stderr" ] || fail "error with --json leaked stderr"

set +e
OUT="$("$ARB" forest add --json 2>"$WORK/stderr")"
CODE=$?
set -e
[ "$CODE" -eq 2 ] || fail "expected exit 2 for missing argument, got $CODE"
check_json '.error.code == "bad-usage"' "$OUT"

set +e
OUT="$("$ARB" forest add "$WORK/orders-api" --json --provider bogus 2>"$WORK/stderr")"
CODE=$?
set -e
[ "$CODE" -eq 2 ] || fail "expected exit 2 for invalid provider, got $CODE"
check_json '.error.code == "bad-usage"' "$OUT"
echo "PASS: exit codes 2/7 and JSON error shape"

# 8. XDG_CONFIG_HOME fallback when ARBORIST_HOME is unset.
unset ARBORIST_HOME
mkdir -p "$WORK/xdg-repo"
git_init "$WORK/xdg-repo/demo" main
OUT="$("$ARB" forest add "$WORK/xdg-repo/demo" --json)"
check_json '.added == true and .repo.name == "demo"' "$OUT"
[ -f "$XDG_CONFIG_HOME/arborist/forest.json" ] || fail "XDG_CONFIG_HOME state file missing"
echo "PASS: XDG_CONFIG_HOME fallback"

echo "ALL AC-F1 CHECKS PASSED"
