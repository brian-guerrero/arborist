#!/bin/sh
# AC-H2: creates a grove. `arb new`'s repo selection is an interactive view, so the
# action opens it as a pane; arb then creates the herdr workspace itself (AC-H7).
set -u

PLUGIN_ROOT="${HERDR_PLUGIN_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}"
. "$PLUGIN_ROOT/lib/context.sh"

arborist_open_pane new
