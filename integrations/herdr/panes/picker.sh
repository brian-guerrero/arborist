#!/bin/sh
# Grove picker pane (AC-H4): lists every grove — each row an arborist:// link (AC-H6) —
# and resolves a typed query through `arb open`, so the matching is exactly `arb go`'s
# (AC-N7/N8), including the arb picker on an ambiguous tie (AC-N4). Choosing a grove
# opens or focuses its herdr workspace (AC-H5).
set -u

# herdr sets HERDR_PLUGIN_ROOT for pane commands; the fallback covers manual runs.
PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arb="$(arborist_arb)" || { echo "arb is not on PATH; install arborist first."; exit 1; }
command -v jq >/dev/null 2>&1 || { echo "jq is required for the picker pane."; exit 1; }

list="$("$arb" status --json --offline 2>/dev/null)" || list='{"groves":[]}'

clear 2>/dev/null || true
echo "groves (control-click a row, or type a query):"
echo
echo "$list" | jq -r '.groves[] | "\(.name)\t\(.slug // "")\t\(.state)"' | while IFS="$(printf '\t')" read -r name slug state; do
    row="$name"
    [ -n "$slug" ] && row="$row  ($slug)"
    row="$row  [$state]"
    printf '  '
    arborist_link "arborist://grove/$name" "$row"
    echo
done
echo

while :; do
    printf 'grove query (enter to open, empty to cancel): '
    read -r query || exit 0
    [ -n "$query" ] || exit 0

    # arb resolves the query: unique match opens; ambiguous opens arb's own picker
    # (exit 2 lists the candidates off a TTY); not found says so (exit 7).
    if "$arb" open "$query" --herdr; then
        exit 0
    fi
    echo "try again."
done
