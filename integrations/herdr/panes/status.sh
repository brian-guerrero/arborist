#!/bin/sh
# Grove status pane (AC-H3): every tree's branch, ahead/behind counts, and dirty state,
# read from `arb status --json`, refreshed while the workspace is open. The header is an
# arborist:// link (AC-H6): control-click it to open the grove's workspace.
set -u

# herdr sets HERDR_PLUGIN_ROOT for pane commands; the fallback covers manual runs.
PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arb="$(arborist_arb)" || { echo "arb is not on PATH; install arborist first."; exit 1; }
command -v jq >/dev/null 2>&1 || { echo "jq is required for the status pane."; exit 1; }

grove="$(arborist_context_grove)"
[ -n "$grove" ] || { echo "No grove in this herdr context; open the pane from a grove workspace."; exit 1; }

while :; do
    if ! out="$("$arb" status "$grove" --json --offline 2>&1)"; then
        # The grove may have been pruned while this pane was open (AC-H7).
        clear 2>/dev/null || true
        echo "Grove '$grove' is no longer in the forest; closing."
        echo "$out"
        sleep 3
        exit 0
    fi

    clear 2>/dev/null || true
    printf 'grove '
    arborist_link "arborist://grove/$grove" "$grove"
    echo "$out" | jq -r '.groves[0] | "  [\(.state)]  \(.path)"'
    echo
    echo "$out" | jq -r \
        '.groves[0].trees[] | if .error then "  \(.repo)  unknown" else "  \(.repo)  \(.branch)  ↑\(.ahead) ↓\(.behind)  ●\(.dirtyFiles)" end'
    printf '\nrefreshing every 5s · '
    arborist_link "arborist://grove/$grove" "control-click to open the workspace"
    echo

    sleep 5
done
