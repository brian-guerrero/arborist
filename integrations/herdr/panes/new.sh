#!/bin/sh
# The `arb new` view (AC-H2: create a grove). arb's repo selection is a TUI, so the
# action opens it as a pane; a herdr workspace is created afterwards (AC-H7).
set -u

# herdr sets HERDR_PLUGIN_ROOT for pane commands; the fallback covers manual runs.
PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arb="$(arborist_arb)" || { echo "arb is not on PATH; install arborist first."; exit 1; }

"$arb" new "$@"
status=$?
echo
echo "done (exit $status); the herdr workspace appears if a server is running."
sleep 2
exit $status
