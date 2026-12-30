# arborist — the herdr plugin

[arb](../../README.md) manages a forest of git repositories and groves: one folder per
feature holding a git worktree for every repository the feature touches. This plugin
puts groves inside herdr: a live status pane, a grove picker, and actions for the
common arb commands (AC-H1..H8 in [Arborist-ACs.md](../../Arborist-ACs.md)).

The plugin is only a manifest. Its commands run `arb herdr <entrypoint>`, which takes the
grove from the context herdr passes and runs the ordinary arb command or view, so there
are no scripts, no build step, and no daemon (AC-Q6). It needs an `arb` of the same
version on the herdr server's `PATH`.

## Install

From a checkout of this repository:

```sh
herdr plugin link <arborist-checkout>/integrations/herdr
```

From GitHub:

```sh
herdr plugin install <owner>/arborist/integrations/herdr
```

`arb` itself links workspaces from its side: `arb open <grove> --herdr` focuses the
grove's existing workspace or creates one with a terminal pane per tree plus the status
pane, and `arb new`/`arb prune` create and close workspaces automatically whenever a
herdr server is running (`[herdr] enabled = "auto"` in `~/.config/arborist/config.toml`;
`"never"` turns all of it off).

## What you get

| Where | What |
| --- | --- |
| **Grove status pane** (AC-H3) | One pane per workspace: `arb status --watch` for its grove, with branches, ahead/behind counts, dirty files, PR state, and the view's keys (open, sync, prune). |
| **Grove picker** (AC-H4) | The `arborist.pick` action: `arb go`'s picker in a popup. Choosing a grove opens or focuses its workspace. |
| **Actions** (AC-H2) | `arborist.open`, `arborist.pick`, `arborist.new`, `arborist.sync`, `arborist.rebase`, `arborist.prune`. All but `open` run in a popup, which stays open until you press Enter so you can read the result. `sync` and `rebase` offer the picker outside a grove. |
| **Links** (AC-H6) | Control-click an `arborist://grove/<key>` link to open that grove's workspace. `arb new` prints one for the grove it made. |
| **worktree.created** (AC-H7) | A worktree created inside herdr registers its repository in the arb forest (`arb forest add`; duplicates are a no-op). |

Bind the picker to a key if you like:

```toml
# herdr keybindings
[[keys.command]]
key = "prefix+g"
type = "plugin_action"
command = "arborist.pick"
description = "pick an arb grove"
```

## Notes

- Everything is optional and best-effort (AC-H8): with herdr closed, no arb command
  changes behavior; with arb missing from `PATH`,
  herdr reports it in `herdr plugin log list --plugin arborist`.
- The prune action is a dry run by design (AC-P1): the typed `y` prints the exact
  removal plan; nothing is removed without `--apply`.
- `ARB_GROVE_KEY` is set by arb when it opens the status pane; when you open one by
  hand, the pane resolves its grove from the workspace's cwd.
