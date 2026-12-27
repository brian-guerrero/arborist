#!/bin/sh
# AC-H2: a prune dry run. The pane runs `arb prune`, which on a TTY is the interactive
# review; the typed y only prints the removal plan (nothing is removed without --apply).
set -u

PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arborist_open_pane prune
