#!/bin/sh
# AC-H7: a worktree created inside herdr registers its repository in the arb forest, so
# groves made from herdr become part of the forest. `arb forest add` on an already
# registered repository is a no-op (AC-F4), so this is safe to run for every worktree.
# Event hooks must never block herdr: every failure here is quiet.
set -u

repo=$(printf '%s' "${HERDR_PLUGIN_EVENT_JSON:-}" | jq -r '.data.workspace.worktree.repo_root // empty' 2>/dev/null)
[ -n "$repo" ] || exit 0

if command -v arb >/dev/null 2>&1; then
    if out=$(arb forest add "$repo" 2>&1); then
        printf 'arborist: registered %s in the forest.\n' "$repo"
    else
        printf 'arborist: could not register %s: %s\n' "$repo" "$(printf '%s\n' "$out" | head -n 1)"
    fi
fi
