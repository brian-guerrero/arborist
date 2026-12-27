#!/bin/sh
# A pane that runs one arb command for the current workspace's grove, then waits so the
# result stays readable. Used by the sync and rebase entrypoints (AC-H2).
#
# usage: run.sh <sync|rebase> [extra arb options...]
set -u

# herdr sets HERDR_PLUGIN_ROOT for pane commands; the fallback covers manual runs.
PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

command="$1"
shift

arb="$(arborist_arb)" || { echo "arb is not on PATH; install arborist first."; exit 1; }

grove="$(arborist_context_grove)"
[ -n "$grove" ] || { echo "No grove in this herdr context; run this from a grove workspace."; exit 1; }

echo "arb $command $grove"
echo
"$arb" "$command" "$grove" "$@"
status=$?

echo
printf 'arb %s finished (exit %s). press enter to close.' "$command" "$status"
read -r _ || true
exit $status
