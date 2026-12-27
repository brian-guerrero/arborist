#!/bin/sh
# AC-H2/H6: opens a grove's herdr workspace. Reached three ways: a control-clicked
# arborist://grove/<key> link (HERDR_PLUGIN_CLICKED_URL), the pane env ARB_GROVE_KEY,
# or the current workspace's grove (a workspace cwd inside a grove, AC-N12).
set -u

PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arb="$(arborist_arb)" || { echo "arb is not on PATH; install arborist first."; exit 1; }

url="${HERDR_PLUGIN_CLICKED_URL:-}"
if [ -n "$url" ]; then
    key="${url#arborist://grove/}"
elif [ -n "${ARB_GROVE_KEY:-}" ]; then
    key="$ARB_GROVE_KEY"
else
    key="$(arborist_context_grove)"
fi

[ -n "$key" ] || { echo "No grove in this context; use the picker action (arborist.pick)."; exit 1; }

exec "$arb" open "$key" --herdr
