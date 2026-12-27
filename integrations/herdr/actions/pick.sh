#!/bin/sh
# AC-H4: opens the grove picker pane over the calling pane.
set -u

PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arborist_open_pane picker
