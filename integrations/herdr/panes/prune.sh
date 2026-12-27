#!/bin/sh
# The `arb prune` review (AC-H2: a prune dry run). Safe by default: the review lists
# candidates and the typed y prints the exact removal plan; nothing is removed without
# --apply (AC-P1). Waits for Enter so the plan stays readable before the pane closes.
set -u

# herdr sets HERDR_PLUGIN_ROOT for pane commands; the fallback covers manual runs.
PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arb="$(arborist_arb)" || { echo "arb is not on PATH; install arborist first."; exit 1; }

"$arb" prune "$@"
status=$?
printf '\npress enter to close this pane: '
read -r _
exit $status
