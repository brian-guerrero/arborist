#!/bin/sh
# AC-H2: rebases this workspace's grove onto its default branch, one tree at a time.
# The rebase pane runs `arb rebase <grove>` and waits so conflicts stay readable.
set -u

PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arborist_open_pane rebase
