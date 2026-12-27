#!/bin/sh
# AC-H2: syncs this workspace's grove (fetch + fast-forward, never rewrites history).
# The sync pane runs `arb sync <grove>` and waits so the result stays readable.
set -u

PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arborist_open_pane sync
