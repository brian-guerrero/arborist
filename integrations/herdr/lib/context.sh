#!/bin/sh
# Shared helpers for the arborist herdr plugin scripts (POSIX sh; needs arb and jq).
#
# The plugin's entire API is the arb CLI plus the herdr CLI through HERDR_BIN_PATH.

# Prints the arb binary path, or exits non-zero when arb is not on PATH.
arborist_arb() {
    command -v arb 2>/dev/null
}

# Prints the grove key for the current herdr context, or nothing when it does not
# resolve. Order: the key arb passed via ARB_GROVE_KEY, then the workspace cwd matched
# against `arb status --json` (a path inside a grove resolves to that grove, AC-N12).
arborist_context_grove() {
    arb="$(arborist_arb)" || return 1

    if [ -n "${ARB_GROVE_KEY:-}" ]; then
        printf '%s\n' "$ARB_GROVE_KEY"
        return 0
    fi

    cwd=$(printf '%s' "${HERDR_PLUGIN_CONTEXT_JSON:-}" | jq -r '.workspace_cwd // empty' 2>/dev/null)
    if [ -n "$cwd" ]; then
        "$arb" status --json --offline 2>/dev/null \
            | jq -r --arg cwd "$cwd" '[.groves[] | select($cwd | startswith(.path))][0].name // empty' \
            2>/dev/null
    fi
}

# Opens one of this plugin's panes as a popup over the calling pane. herdr resolves the
# popup's position from the caller's HERDR_PANE_ID, so this works when the action was
# invoked from inside herdr (palette or keybinding) and prints guidance otherwise.
arborist_open_pane() {
    entrypoint="$1"
    herdr="${HERDR_BIN_PATH:-herdr}"

    if [ -z "${HERDR_PANE_ID:-}" ]; then
        echo "arborist: invoke this action from inside herdr so the pane has a position."
        return 1
    fi

    "$herdr" plugin pane open --plugin arborist --entrypoint "$entrypoint" --placement popup
}

# Renders TEXT as an OSC-8 hyperlink to URL (AC-H6: control-click opens the grove).
arborist_link() {
    printf '\033]8;;%s\033\\%s\033]8;;\033\\' "$1" "$2"
}
