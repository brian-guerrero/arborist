#!/usr/bin/env bash
# Runs arb's tests, or a shell to try arb in, cut off from the real desktop and herdr session.
#
#   tests/sandbox.sh                  run every suite (in parallel with bubblewrap)
#   tests/sandbox.sh ac-q8 ac-x       run some suites
#   tests/sandbox.sh shell            a shell with arb on PATH and a small demo forest
#   tests/sandbox.sh run <cmd...>     run any command inside
#
# Every suite re-runs itself through `run`, so tests/ac-*.sh is safe to start directly too.
#
# With bubblewrap (Linux) the inside has an empty home, /tmp, and /run, no network, and its own
# processes, so no herdr, Wayland, D-Bus, or editor socket is reachable. Elsewhere the
# environment is rebuilt from nothing, which drops HERDR_SOCKET_PATH and the display variables:
# HERDR_SESSION alone is not enough, because HERDR_SOCKET_PATH, set in every herdr pane, wins.
#
#   ARB=<path>      the binary to test (default: the published linux-x64 one)
#   KEEP_OUT=1      keep the sandbox's /tmp and print where it is
#   NO_BWRAP=1      force the environment-only fallback
set -euo pipefail

TESTS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(dirname "$TESTS")"
ARB="${ARB:-$ROOT/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb}"
[[ "$ARB" == /* ]] || ARB="$PWD/$ARB"

has_bwrap() {
  [[ -z "${NO_BWRAP:-}" ]] && command -v bwrap >/dev/null 2>&1 \
    && bwrap --ro-bind / / --dev /dev --proc /proc --unshare-pid --unshare-net true 2>/dev/null
}

run() {
  # Editors on PATH are replaced by stubs, so opening a grove never starts a real one.
  local env=(
    ARB_SANDBOX=1 ARB="$ARB" KEEP_OUT="${KEEP_OUT:-}" LANG="${LANG:-C.UTF-8}" TERM="${TERM:-xterm-256color}"
    HERDR_SESSION=arb-ac-off
  )
  if has_bwrap; then
    local tmp=(--tmpfs /tmp)
    if [[ -n "${KEEP_OUT:-}" ]]; then
      local kept
      kept="$(mktemp -d "${TMPDIR:-/tmp}/arb-sandbox.XXXXXX")"
      echo "sandbox /tmp is kept in $kept" >&2
      tmp=(--bind "$kept" /tmp)
    fi
    # The repository and the binary are mounted last because they usually live in the home.
    exec bwrap --ro-bind / / --dev /dev --proc /proc "${tmp[@]}" \
      --tmpfs /home --tmpfs /root --tmpfs /run --dir /tmp/opencode --dir /home/sandbox \
      --ro-bind "$ROOT" "$ROOT" --ro-bind-try "$(dirname "$ARB")" "$(dirname "$ARB")" \
      --unshare-pid --unshare-net --unshare-ipc --die-with-parent --chdir "$ROOT" \
      env -i "${env[@]}" HOME=/home/sandbox PATH="$TESTS/stubs:/usr/local/bin:/usr/bin:/bin" "$@"
  fi

  local home
  home="$(mktemp -d "${TMPDIR:-/tmp}/arb-sandbox-home.XXXXXX")"
  mkdir -p /tmp/opencode
  local code=0
  env -i "${env[@]}" HOME="$home" PATH="$TESTS/stubs:$PATH" "$@" || code=$?
  rm -rf "$home"
  exit "$code"
}

suites() {
  local names=("$@") out failed=0 name
  if [[ ${#names[@]} -eq 0 ]]; then
    for name in "$TESTS"/ac-*.sh; do names+=("$(basename "$name" .sh)"); done
  fi
  out="$(mktemp -d "${TMPDIR:-/tmp}/arb-suites.XXXXXX")"
  # Without separate process lists, ac-q8 could signal another suite's arb: go one by one.
  local parallel=1
  has_bwrap || parallel=0
  for name in "${names[@]}"; do
    [[ -f "$TESTS/$name.sh" ]] || { echo "No such suite: $name" >&2; exit 2; }
    (
      code=0
      bash "$TESTS/$name.sh" > "$out/$name" 2>&1 || code=$?
      echo "$code" > "$out/$name.code"
    ) &
    [[ "$parallel" == 1 ]] || wait
  done
  wait
  for name in "${names[@]}"; do
    if [[ "$(cat "$out/$name.code")" == 0 ]]; then
      echo "ok    $name: $(tail -n 1 "$out/$name")"
    else
      failed=1
      echo "FAIL  $name"
      sed 's/^/      /' "$out/$name" | tail -n 40
    fi
  done
  rm -rf "$out"
  exit "$failed"
}

# Runs inside the sandbox: a forest with two repos and two groves to play with.
demo() {
  export PATH="$(dirname "$ARB"):$PATH" ARBORIST_HOME="$HOME/.config/arborist"
  mkdir -p "$ARBORIST_HOME"
  printf 'schema_version = 1\n\n[forest]\nroot = "%s/forest"\n' "$HOME" > "$ARBORIST_HOME/config.toml"
  git config --global user.name sandbox
  git config --global user.email sandbox@example.com
  git config --global init.defaultBranch main
  local repo
  for repo in api web; do
    git init -q --bare "$HOME/remotes/$repo.git"
    git clone -q "$HOME/remotes/$repo.git" "$HOME/src/$repo" 2>/dev/null
    git -C "$HOME/src/$repo" commit -q --allow-empty -m init
    git -C "$HOME/src/$repo" push -q -u origin main 2>/dev/null
    git -C "$HOME/src/$repo" remote set-head origin -a >/dev/null
    arb forest add "$HOME/src/$repo" --quiet >/dev/null
  done
  arb new demo-1 --repos api,web --quiet >/dev/null
  arb new demo-2 --repos api --quiet >/dev/null
  echo wip > "$HOME/forest/demo-1/api/wip.txt"
  cd "$HOME"
  echo "arb sandbox: try 'arb', 'arb go', or 'arb prune'. 'exit' throws it all away."
  PS1='(arb sandbox) \w \$ ' exec bash --norc -i
}

case "${1:-}" in
  run) shift; run "$@" ;;
  shell) run bash "$TESTS/sandbox.sh" demo ;;
  demo) [[ -n "${ARB_SANDBOX:-}" ]] || { echo "Use: tests/sandbox.sh shell" >&2; exit 2; }; demo ;;
  -h|--help) sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//' ;;
  *) suites "$@" ;;
esac
