# Arborist (arb): acceptance criteria and API shape

Dec 17, 2026 · @Brian Guerrero

## Overview

arb (Arborist) is a .NET command-line tool that manages a forest of git repositories and groves, one folder per feature holding a git worktree for every repository the feature touches. Its goal is to make starting, switching between, checking and cleaning up multi-repo feature work take seconds and never lose work.

**In scope**

- Registering repositories (GitHub or any git remote) in a forest.
- Creating groves with matching branches and worktrees across repositories.
- Fast navigation, one-screen status, safe pruning and cross-tree sync.
- IDE workspace generation, first-class herdr integration, an extension system, and an installable Claude skill.

**Out of scope**

- Replacing git, lazygit or an IDE. arb does not reimplement them, and only herdr gets first-class integration; everything else is an extension or a recipe.
- Requiring GitHub, the gh CLI or any AI service; all are optional providers.
- Hosting, syncing the forest between machines, or managing remote branches beyond push and pull.

## Domain model

![Diagram: A grove holds one tree per repository, on a branch named for the grove (domain model · forest, repositories, groves, trees)](images/chart-d5dbb4e61dbd7033.png)

+ Forest · registered repositories · On disk: forest/feature-x/shared-lib and forest/feature-x/orders-api
  + shared-lib
  + orders-api
  + billing-api
  + feature-x
    + shared-lib tree · branch feature-x
    + orders-api tree · branch feature-x
  + fix-retry
    + billing-api tree · branch fix-retry
+ shared-lib tree → shared-lib: worktree of
+ orders-api tree → orders-api
+ billing-api tree → billing-api

A forest registers repositories once; each grove then gets one tree, a git worktree, for every repository it touches, all on a branch named for the grove.

- **Forest**: the registry of repositories and groves, plus the root folder that holds groves.
- **Repository**: an existing git clone registered by path or URL, with a default branch and an optional provider.
- **Grove**: one feature, stored as a folder named for its key under the forest root; the key can be any text, such as a ticket (T-90) or a name, and an optional slug adds a readable title.
- **Tree**: a git worktree of one repository inside a grove.

## Acceptance criteria

Each criterion is testable from the command line. IDs are stable so tests and issues can reference them.

### Forest

- **AC-F1** Given a path or git URL, `arb forest add` registers the repository, detects its default branch, and returns in under 2 seconds for a local path.
- **AC-F2** `arb forest add` accepts any git remote, not only GitHub, and records the remote provider as `github`, `gitlab`, `azure`, or `none`.
- **AC-F3** `arb init` scans a directory, lists the repositories it found, and registers the ones the user confirms; with `--yes` it registers all.
- **AC-F4** Adding a repository twice is a no-op that reports the existing entry and exits 0.
- **AC-F5** Deleting or moving a registered repository on disk makes `arb status` report it as `missing`, never crash.

### Groves

- **AC-G1** `arb new <name> --repos a,b` creates one worktree per repository under `<forest>/<grove>/<repo>`, all on a branch named `<name>`, created from each repository’s default branch.
- **AC-G2** If any step fails, `arb new` removes everything it created and leaves the forest unchanged.
- **AC-G4** Grove names are unique within the forest; a duplicate name fails with exit code 3 and creates nothing.
- **AC-G5** A grove can gain or lose a repository later with `arb grove add` and `arb grove remove`. Removing the last tree removes the grove itself: its folder, its `.arborist` metadata, and its state entry go, and `grove.pruning`/`grove.pruned` hooks run as they do for prune.

### Navigation and shell

- **AC-N1** `arb path <grove> [repo]` prints exactly one absolute directory on stdout and nothing else.
- **AC-N2** After `arb init <shell>` output is installed, `arb go <grove>` changes the shell's directory; with no argument it opens a fuzzy picker — also through the wrapper, which passes `ARB_RESULT_FILE` and keeps the terminal attached to arb instead of capturing stdout (capturing stdout disables interactive views), then reads the chosen directory from that file and cds. The picker filters as you type using the same key normalization as `arb go` (AC-N7) plus the slug, shows the query and match count, lets Backspace edit the query, and fills in per-grove dirty badges from background git reads so it never blocks. `arb path` with no argument opens the same picker on a TTY.
- **AC-N3** `arb go -` returns to the previously used grove.
- **AC-N4** Fuzzy matching resolves a unique prefix without a picker, and a tie opens the picker.
- **AC-N5** Shell init scripts exist for bash, zsh, fish, and PowerShell, each with tab completion for grove and repository names.
- **AC-N6** A grove key can be any text made of letters, digits, `.`, `_`, and `-`; a slug is optional and, when present, is stored as the grove’s title.
- **AC-N7** `arb go` compares keys case-insensitively, ignoring `-`, `_`, and leading zeros in digit runs, so `t90`, `T90`, `T-90`, and `t-090` reach the same grove.
- **AC-N8** Resolution order is exact key, normalized key, grove folder name or full path, then prefix of the key, then fuzzy match on the slug; a digit run must match in full, so `t9` never matches `t90`.
- **AC-N9** Two keys that normalize to the same form are rejected at creation with exit code 3.
- **AC-N10** By default the grove folder is named for the key alone; with the folder\_slug setting on it is named \<key>-\<slug>. The slug appears in status, the picker, and `--json`, and can fill `{slug}` in the branch pattern.
- **AC-N11** Resolution reads only the forest state, so `arb go` works from any directory, including outside a git repository.
- **AC-N12** `arb go` and `arb path` accept a key, a slug, a folder name, or an absolute or relative path; a path inside a grove resolves to that grove, and a path inside a tree resolves to that tree.
- **AC-N13** With folder\_slug on, changing a grove’s slug renames its folder and regenerates its workspace files, and warns when an IDE has the old folder open.

### Status

- **AC-S1** `arb status` shows, per tree: branch, ahead and behind counts, number of dirty files, and PR state when a provider is available.
- **AC-S2** Status for a forest of 10 groves and 30 trees renders in under 1 second without network access.
- **AC-S3** Network calls to a provider never block the first render: the interactive dashboard renders from local git first and PR state fills in on later frames as results arrive; text and JSON output skip provider results it cannot get in time, and `--offline` skips them entirely.
- **AC-S4** `arb prompt` prints a short segment (for example `feature-x ↑2 ●1`) in under 50 ms and prints nothing outside a grove.

### Prune

- **AC-P1** `arb prune` without flags is a dry run that lists each candidate and the reason: `merged`, `pr-closed`, `stale`, or `missing`. A zero-commit branch — a fresh grove whose branch still sits on the default branch's first-parent chain and whose reflog shows nothing but its creation — is not a `merged` candidate; an untouched grove only becomes prunable through `stale`, a provider PR, or a manual tick in the review. On a TTY the dry run is the interactive review: every grove and tree is listed, safe candidates arrive pre-ticked, and the typed `y` at the confirm step only prints the exact removal plan and the command to apply it; nothing is removed without `--apply`.
- **AC-P2** `arb prune --apply` never removes a tree that has uncommitted changes or unpushed commits, and prints why each was skipped. In the review such trees are listed but locked: they cannot be ticked until they are forced (AC-P8), and the selected row shows the reason and how to unlock it. Each ticked tree is re-verified right before removal, so a tree that became dirty after the review opened is skipped, not lost.
- **AC-P3** Without a TTY (or with `--yes`), a grove is removed only when all its trees are removable; otherwise it is left intact and reported as `partial`. In the interactive review the ticked trees are removed exactly as ticked: a grove folder is deleted when its last ticked tree goes, and a grove that keeps some trees is reported as partial with its remaining trees intact.
- **AC-P4** With `--keep-branch`, worktrees are removed and local branches stay.
- **AC-P5** `arb undo` restores the trees removed by the most recent prune when their branches still exist.
- **AC-P6** A grove whose PR is merged but whose branch still has local commits is listed as `unsafe`. `arb prune --apply` skips it unless `--force-local-commits` is passed, which also unlocks the tree in the review.
- **AC-P7** The review and `arb prune --json` also list the worktrees of registered repositories that belong to no grove, whatever tool made them, in their own “Not in a grove” section with the same reasons and locks. They are never pre-ticked, and `--apply` without the review never removes them. A repository’s main checkout is never listed, and arb does not scan the disk for repositories that are not registered.
- **AC-P8** In the review, `f` on a locked tree forces that one tree, which unlocks and ticks it; without the review, `--force-dirty` does the same for uncommitted files as `--force-local-commits` does for unpushed commits. When a forced tree is ticked, the confirm step lists the files and commits that would be lost, says that ignored files cannot be restored, and asks for the grove or worktree name instead of `y`, once for each grove that has a forced tree. A tree that changed after that step is skipped, and pressing `f` again locks the tree again. A tree whose state could not be read cannot be forced.
- **AC-P9** Before arb removes a forced tree, it saves the uncommitted and untracked files to a hidden git ref in the source repository, and `arb undo` restores them as unstaged changes, along with the branch’s commits. If saving fails, or the tree contains another git repository whose files git would not save, the tree is not removed.

### Sync

- **AC-D1** `arb sync <grove>` fetches every tree and fast-forwards it to its upstream branch. It never rewrites history and never pushes. A tree that has diverged is reported with its path and the arb rebase command to run.
- **AC-D2** `arb rebase <grove>` rebases each tree onto its default branch, one tree at a time, and stops at the first conflict, listing the conflicted files and that tree’s path. `--continue` resumes and `--abort` restores every tree to where it was before the rebase.

### Open and IDE

- **AC-O1** `arb open <grove>` launches the configured IDE. For VS Code it opens a generated `.code-workspace` file stored in the grove folder; for Zed and other IDEs it opens the grove folder. When none is configured, the first of Zed, VS Code, Rider, and Visual Studio found on PATH is used and remembered. Core does not generate solution files.
- **AC-O2** Generated workspace files never appear in a repository’s `git status`.
- **AC-O3** When herdr is detected, `arb open --herdr` creates a herdr workspace for the grove with the panes described under First-class herdr integration.

### Agents and output

- **AC-A1** Every read command accepts `--json` and prints one JSON document to stdout that matches the documented schema.
- **AC-A2** Human-readable messages and progress go to stderr, so stdout stays machine-parseable.
- **AC-A3** `arb skill install` writes the Claude skill to `~/.claude/skills/arborist`, or `.claude/skills/arborist` with `--project`, and `arb doctor` warns when it is older than the installed arb.
- **AC-A4** An optional `--summarize-cmd` runs a user-supplied command over status output and is off by default.

### Quality bars

- **AC-Q1** Cold start of any command is under 100 ms using Native AOT.
- **AC-Q2** No command deletes or overwrites uncommitted work without an explicit flag whose name contains `force`.
- **AC-Q3** The tool runs with only git installed; gh, herdr, and IDEs are optional.
- **AC-Q4** Losing the state file is recoverable: `arb forest rebuild` reconstructs it from disk.
- **AC-Q5** arb requires git 2.30 or newer, and `arb doctor` reports an older version with the fix.
- **AC-Q6** There is no background daemon. `arb status` reads live git, and any cache is optional and disposable.
- **AC-Q7** arb ships as a Native AOT binary for Linux, macOS, and Windows, with no runtime reflection. Every dependency, including the TOML parser, uses source generation. An AOT or trim warning fails the build, and GitHub Actions publishes and smoke-tests each platform’s binary.
- **AC-Q8** In the first release, the grove picker, the new-grove repo selection, and the prune review support the mouse: click to select or tick, double-click to open (or, in the prune review, to reach the confirm step), and the wheel to scroll. The keyboard always works too, and no action is reachable only by mouse. The prune review lists every grove and tree: grove rows tick or untick all their removable trees, `g` ticks the selected row's grove, and locked trees cannot be ticked by either input unless forced (AC-P8). Prune and any removal always ask for a typed confirmation, never a single click or key. Mouse reporting is on only when stdin and stdout are terminals, turns off with `--no-mouse` or `ui.mouse = false`, and the terminal is always restored on exit, error, or Ctrl+C.
- **AC-Q9** The status dashboard ships in the first release with the same rules as the other views: click selects, double-click opens the grove's IDE, the wheel scrolls, and the keyboard always works. It offers `r` refresh, `o`/Enter open, `s` sync, `p` prune review, `c` copy path, `/` filter (Esc clears it), `?` all keys, and `w` to start or stop watching, with `--watch` starting in that mode. Later releases add a right-click context menu (open in IDE, copy path, prune) and the same treatment for the sync and rebase results, the extensions list, and the herdr panes. Mouse reporting blocks normal terminal text selection, so every screen offers a copy-path action.
- **AC-Q10** Every interactive view fits the terminal and adapts while it is resized. The key help and the selected row are always on screen, and a long list scrolls instead of pushing them out. When a row is too wide, the path goes first, then the slug, then the branch is trimmed with `…`; the repo, ahead/behind and dirty counts, state, and `LOCKED` stay. Key help shows the main keys when the full list does not fit, and `?` shows the rest (except in the picker, where typing filters). Below 40 columns or 10 rows the border, padding, and blank lines are dropped. State colors always accompany text or a symbol, and `--no-color` or `NO_COLOR` turns them off.
- **AC-Q11** No interactive view waits on git, a provider, or an IDE. The dashboard's first frame comes from saved state and each tree fills in as its read finishes; refresh, sync, and open run in the background while navigation and quitting keep working, and quitting during a sync or open lets it finish. One refresh runs at a time. PR state is looked up on opening and on `r`, not on watch ticks. The prune review opens at once, and nothing can be ticked or accepted until every safety check has finished.
- **AC-Q12** Tick lists share their keys: Space ticks the selected row and moves to the next one (past a grove row, to the next grove), Enter submits, and Esc cancels. When a key cannot do what it says (nothing is ticked, the row is locked) or an action started in a view ends with a warning, a popup over the view says why; Enter, Esc, Space, or a click closes it, and no key reaches the view until then.

## CLI surface

The binary is `arb` (long name `arborist`). Daily commands are top-level verbs; less frequent ones sit under `forest`, `grove`, and `skill`. Every command accepts `--json`, `--quiet`, and `--no-color`; commands that change disk state also accept `--dry-run`.

| Command | Purpose | Key options |
| --- | --- | --- |
| `arb init [shell]` | First-run scan, or print shell integration for bash, zsh, fish, or pwsh | `--yes`, `--root <dir>` |
| `arb forest add <path\|url>` | Register a repository | `--name`, `--provider` |
| `arb forest list` | List registered repositories | `--json` |
| `arb forest remove <repo>` | Unregister (never deletes files) |  |
| `arb forest rebuild` | Rebuild state from disk |  |
| `arb new <key> [slug]` | Create a grove | `--repos`, `--from <branch>` |
| `arb grove add\|remove <grove> <repo>` | Change a grove’s repositories |  |
| `arb status [grove]` | One-screen state; interactive on a TTY | `--offline`, `--watch` |
| `arb go [grove]` | Change directory (needs shell integration) | `-` for previous |
| `arb path <grove> [repo]` | Print a directory |  |
| `arb open [grove]` | Open IDE workspace | `--ide`, `--herdr` |
| `arb sync [grove]` | Update trees from the default branch | `--merge`, `--rebase` |
| arb rebase \[grove\] | Rebase each tree onto its default branch | --continue, --abort |
| `arb prune` | Remove finished groves (dry run by default; interactive review on a TTY) | `--apply`, `--keep-branch`, `--older-than`, `--force-local-commits`, `--force-dirty` |
| `arb undo` | Restore the last prune |  |
| `arb prompt` | Short shell-prompt segment |  |
| `arb skill install\|update\|uninstall` | Manage the Claude skill | `--project` |
| `arb doctor` | Check git, providers, shell integration, skill version |  |
| arb ext install, link, list, enable, disable, remove, trust | Manage extensions | --yes |
| arb x \<extension> \<command> | Run an extension command | --grove \<key> |
| arb grove meta get\|set \<name> \[value\] | Read or write grove metadata | --json |

**Rules for the surface**

- Grove and repository arguments accept unique prefixes and fuzzy matches; an ambiguous match opens a picker on a TTY and fails with exit code 2 otherwise.
- With no arguments on a TTY, `arb` opens the interactive status view.
- Commands never prompt when stdin is not a TTY; they use defaults or fail with a message that names the missing flag.

## JSON output contract

Every `--json` command prints a single JSON object to stdout with a `schemaVersion` field; only additive changes happen within a major version. Property names are camelCase, paths are absolute, and timestamps are ISO 8601 UTC.

```json
{
  "schemaVersion": 1,
  "forest": "/home/brian/forest",
  "groves": [
    {
      "name": "feature-x",
      "path": "/home/brian/forest/feature-x",
      "state": "active",
      "trees": [
        {
          "repo": "shared-lib",
          "path": "/home/brian/forest/feature-x/shared-lib",
          "branch": "feature-x",
          "ahead": 2,
          "behind": 0,
          "dirtyFiles": 0,
          "pr": { "provider": "github", "number": 41, "state": "open" },
          "pruneCandidate": null
        },
        {
          "repo": "orders-api",
          "path": "/home/brian/forest/feature-x/orders-api",
          "branch": "feature-x",
          "ahead": 0,
          "behind": 1,
          "dirtyFiles": 3,
          "pr": null,
          "pruneCandidate": null
        }
      ]
    }
  ],
  "warnings": []
}
```

**Field rules**

- `state` is one of `active`, `partial`, `missing`.
- `pr` is `null` when no provider is available or no PR exists; `pr.state` is `open`, `merged`, or `closed`.
- `pruneCandidate` is `null` or `{ "reason": "merged" | "pr-closed" | "stale" | "missing", "safe": true | false }`; `safe` is `false` when the tree has dirty files or unpushed commits.
- A tree’s `error` is `null`, or says why git could not report on it in time. Its branch and counts are then unknown and `pruneCandidate` is `null`; `arb prune` lists it under `skipped`.
- `arb prune` returns `{ "schemaVersion": 1, "dryRun": true, "removed": [], "skipped": [{ "repo", "path", "why" }] }`.
- Errors with `--json` print `{ "schemaVersion": 1, "error": { "code": "grove-exists", "message": "...", "hint": "..." } }` to stdout and set a non-zero exit code.
- `warnings` carries non-fatal problems, such as an unreachable provider, so a caller can show them without failing.
- `name` is the grove key. `slug` is `null` or a short readable title; `arb go` searches both.

## Shell, IDE, and herdr integration

| Integration | What arb provides | Contract |
| --- | --- | --- |
| Shell | `arb init <shell>` prints a wrapper function and completions | The wrapper intercepts `go` and `cd`: it runs `command arb go`/`command arb path` with `ARB_RESULT_FILE` set to a temp file, keeps the terminal attached (never captures stdout, so the picker renders), then cds to the directory arb wrote there. Everything else passes through unchanged. `arb doctor` warns when an installed integration predates this protocol. |
| Prompt | `arb prompt` | Prints a segment such as `feature-x ↑2 ●1`, or nothing outside a grove, in under 50 ms. |
|  |  |  |
|  |  |  |
|  |  |  |
| herdr | `arb open --herdr` | Creates a workspace with one pane per tree through the herdr CLI. A plugin manifest declares `arb` actions and a handler for `worktree.created`. |
| GitHub | PR and CI state | Read through `gh ... --json` when `gh` is installed and the remote is GitHub; otherwise plain git (`branch --merged`, upstream tracking). |
| AI summaries | `--summarize-cmd "<command>"` | Off by default; pipes status text to the given command and prints its output. arb ships no model client. |

### First-class herdr integration

herdr is the only tool arb supports in core. The integration lives in `integrations/herdr` and uses only the herdr CLI and its socket, with no SDK. Its pane and link-handler support must be confirmed against the current herdr plugin docs before building.

- **AC-H1** The integration is a herdr plugin with a manifest, installable with herdr’s own plugin install or link command.
- **AC-H2** The plugin declares actions for the common arb commands: open a grove, create a grove, sync, rebase, and a prune dry run.
- **AC-H3** A grove status pane shows each tree’s branch, ahead and behind counts, and dirty state from `arb status --json`, and refreshes while the workspace is open.
- **AC-H4** A grove picker pane lists groves with the same matching as `arb go`, and choosing one opens or focuses that grove’s workspace.
- **AC-H5** `arb open --herdr` creates a workspace named for the grove key, with one terminal pane per tree plus the status pane.
- **AC-H6** Ticket keys and grove paths in pane output are link handlers that open the grove.
- **AC-H7** When a grove is created or pruned, arb creates or closes its herdr workspace, and herdr’s `worktree.created` event is handled so groves made from herdr are registered in the forest.
- **AC-H8** Without herdr installed, none of this runs and no command changes behavior.

**Design constraints**

- A child process cannot change its parent shell’s directory, so `go` always depends on the shell wrapper. `arb path` stays a pure function: one path on stdout, messages on stderr.
- Generated files live in the grove folder, never inside a repository, so they cannot be committed by accident and are removed with the grove.
- Every integration is optional and detected at run time; a missing tool disables its feature and `arb doctor` says so.

## Extensions

Arb’s core stays small and makes no assumptions about how a forest or grove is used. Extensions add behavior: they are external programs in any language, declared in a manifest, that arb runs at lifecycle events or on demand. The arb CLI is their API, so there is no SDK. Extensions are optional: with all of them disabled, every core command still works.

**What extensions are for**

| Extension | Trigger | What it does |
| --- | --- | --- |
| VS Code workspace | `grove.created` | Writes `<key>.code-workspace` with a folder per tree and an `extensions.recommendations` list. A recipe, not a bundled extension: arb open already writes a basic workspace file (AC-O1), and this shows how an extension writes a richer one. |
| Aspire host | `arb x aspire init` | Asks an agent to build an Aspire AppHost in the grove folder that wires up the grove’s projects. The prompt can also ask for a combined solution file that includes them. |
| Debrief | `arb x debrief` | Reads the grove’s ticket or issue (Jira, GitHub, or another source) plus git history across its trees and writes a debrief. |

**Manifest**

Each extension is a folder with an `arborist-extension.toml`. Commands are argv arrays, not shell strings.

```toml
schema_version = 1
id = "vscode-workspace"
name = "VS Code workspace"
version = "0.1.0"
min_arb_version = "0.1.0"

[[hooks]]
on = "grove.created"
run = ["./generate.sh"]

[[hooks]]
on = "grove.retitled"
run = ["./generate.sh"]

[[commands]]
name = "workspace"
title = "Regenerate the workspace file"
run = ["./generate.sh"]
```

**Events**

| Event | When | Can block |
| --- | --- | --- |
| `forest.repo-added` | After a repository is registered | No |
| `grove.creating` | Before any worktree is created | Yes |
| `grove.created` | After the grove and all trees exist | No |
| `grove.opened` | After `arb open` launches the IDE | No |
| `grove.synced` | After `arb sync` finishes | No |
| `grove.pruning` | Before a grove is removed | Yes |
| `grove.pruned` | After a grove is removed | No |
| `grove.retitled` | After a key’s slug or folder changes | No |

**What an extension receives**

- Environment variables: `ARB_BIN`, `ARB_EVENT`, `ARB_EXT_ID`, `ARB_FOREST_ROOT`, `ARB_GROVE_KEY`, `ARB_GROVE_PATH`, `ARB_EXT_CONFIG_DIR`, `ARB_EXT_STATE_DIR`.
- `ARB_CONTEXT_JSON`: one JSON document with the event, the forest root, and the grove (key, slug, path, metadata, and each tree’s repository, path, and branch).
- Stdin closed, working directory set to the extension folder.
- The `arb` CLI with `--json` for anything else, such as `arb status --json` or `arb grove meta get`.

**Grove metadata.** `arb grove meta get|set <name> [value]` stores small key-value data in the grove folder, such as a ticket URL or issue number. Extensions read and write it, so a debrief extension knows which ticket a grove belongs to. Metadata is removed with the grove.

**Install and trust**

- `arb ext install <path|git-url>` shows the manifest’s hooks and commands and asks for confirmation. `arb ext link <path>` registers a folder for development. Also `list`, `enable`, `disable`, `remove`, and `trust`.
- Install sources are git URLs and local paths for now. The manifest already carries `id`, `version`, and `min_arb_version`, so a registry can be added later without changing any extension.
- Extensions are not sandboxed: they run with the user’s permissions. Extensions that come from a forest folder, which can be shared, do not run until the user runs `arb ext trust`; trust is recorded per extension and content hash.

**Acceptance criteria**

- **AC-X1** `arb ext install` shows the extension’s id, hooks, and commands and requires confirmation; `--yes` skips it.
- **AC-X2** An extension is any executable declared as an argv array in `arborist-extension.toml`.
- **AC-X3** For each event, arb runs the matching hooks in install order with the environment variables and `ARB_CONTEXT_JSON` above, stdin closed, and the extension folder as working directory.
- **AC-X4** A hook on a blocking event aborts the operation when it exits non-zero, and arb exits with code 4 and error `extension-blocked`; a failing hook on any other event prints a warning and never changes the exit code.
- **AC-X5** A hook that runs longer than 30 seconds, configurable per extension, is stopped and reported as a warning.
- **AC-X6** `arb x <extension> <command>` runs an extension command from any directory, with the grove resolved from `--grove <key>` or the current directory.
- **AC-X7** `arb grove meta get|set` reads and writes grove metadata as JSON and stores it inside the grove folder.
- **AC-X8** Extensions that come from the forest do not run until trusted with `arb ext trust`, and a changed extension must be trusted again.
- **AC-X9** Read-only commands (`status`, `path`, `go`, `prompt`) never run extensions, so they stay within their speed targets.
- **AC-X10** `arb ext list --json` reports each extension’s version, source, enabled state, and trust state, and `arb doctor` warns when an extension needs a newer arb.
- **AC-X11** With every extension disabled, all core commands work.

### Grafting recipes

Core arb has no agent runner. Instead the docs include grafting recipes: copy-and-adapt extensions that show how to graft an agent or tool onto a grove. Recipes are not bundled, installed, or run unless the user installs one.

- **AC-X12** The docs include recipes for a VS Code workspace with recommended extensions, lazygit (a grove-wide config and an open command), an Aspire host built by an agent, and a ticket debrief.
- **AC-X13** Each recipe is a complete extension folder: the manifest, the scripts, and the prompt handed to the agent.
- **AC-X14** The agent recipes run the user’s configured agent CLI non-interactively. The working directory is the grove folder, `ARB_CONTEXT_JSON` is the context, and output is written into the grove folder, never into a tree’s repository unless the user asks.
- **AC-X15** The agent command is set in the extension’s table in `config.toml`, which arb passes to the extension, so arb is not tied to one agent.

### Installable extensions

Some extensions are useful enough to ship as real, versioned packages that people install with `arb ext install <git-url>`. They are not bundled with arb.

- **AC-X16** An issues extension starts a grove from an issue: `arb x issues new <issue>` reads the issue from Jira or GitHub, runs `arb new` with the issue key as the grove key and the title as the slug, and stores the issue URL with `arb grove meta set`. The provider and credentials are set in the extension’s own config. Core arb has no `--from-issue` option.
- **AC-X17** The issues extension can optionally move the issue when the grove is created or pruned, using the `grove.created` and `grove.pruned` hooks. It does nothing unless the user turns this on.

## Claude skill and agent-friendly behavior

arb embeds a Claude skill in its binary so the skill always matches the installed version. `arb skill install` writes `SKILL.md` and a `reference.md` to `~/.claude/skills/arborist`, or to `.claude/skills/arborist` with `--project`. Claude Code reads user-level skills from `~/.claude/skills` and project-level ones from `.claude/skills`, and reloads them without a restart.

**Skill contents**

- Frontmatter `name: arborist` and a `description` that says when to use it: groves, the forest, worktrees across repositories, and starting, checking, jumping to, syncing, or cleaning up multi-repo feature work.
- Rules: always pass `--json` when reading, run `arb prune` as a dry run and show the list first, never use `--force` flags, and report why arb refused instead of working around it.
- A short task list: status, new, path, sync, prune.
- A version stamp that `arb doctor` compares with the binary.

**Behavior the skill relies on**

- Stable JSON schemas and exit codes, as defined in this document.
- Errors that name the problem and the next command to run.
- Destructive actions that arb itself refuses without an explicit flag, so safety does not depend on the agent following instructions.
- No prompts when stdin is not a TTY.

## Config and state files

config.toml is hand-edited TOML, read with Tomlyn (arb’s only third-party package, source-generated for Native AOT). forest.json is written by arb as JSON, read with `System.Text.Json`, so that file needs no extra parser. Both live in the XDG config directory (`~/.config/arborist/` on Linux and macOS, `%APPDATA%\arborist\` on Windows), overridable with `ARBORIST_HOME`.

| File | Holds | Edited by |
| --- | --- | --- |
| `config.toml` | Preferences: IDE, sync strategy, stale threshold, forest root, folder slug, summarize command | The user |
| `forest.json` | Registered repositories, groves | arb only |

A target `config.toml`, showing the settings and the grafting recipes configured together. Each extension’s table is passed to it as `config` in `ARB_CONTEXT_JSON`. Secrets are never stored here; extensions read them from the environment.

```toml
# ~/.config/arborist/config.toml
schema_version = 1

[forest]
root = "~/forest"

[groves]
folder_slug = false              # true names folders <key>-<slug>
branch_pattern = "{key}"         # {slug} is also available

[open]
ide = "zed"                      # zed | code | rider | any command

[ui]
mouse = true                     # click, double-click, and wheel in interactive views

[herdr]
enabled = "auto"                 # auto | always | never
status_pane = true
picker_pane = true

# Installable extension
[extensions.issues]
provider = "jira"                # jira | github
base_url = "https://example.atlassian.net"
project = "PROJ"
transition_on_create = "In Progress"
transition_on_prune = "Done"

# Grafting recipes
[extensions.vscode-workspace]
recommended = ["ms-dotnettools.csdevkit", "editorconfig.editorconfig"]

[extensions.lazygit]
command = "lazygit"
config_file = ".lazygit.yml"

[extensions.aspire]
agent = ["claude", "-p"]         # any agent CLI that takes the prompt as an argument
prompt = "prompts/apphost.md"
output = "AppHost"               # folder created in the grove, outside the repos

[extensions.debrief]
agent = ["claude", "-p"]
source = "issues"                # reads the ticket stored in grove metadata
output = "DEBRIEF.md"
```

```json
{
  "schemaVersion": 1,
  "root": "/home/brian/forest",
  "repos": [
    { "name": "shared-lib", "path": "/home/brian/src/shared-lib", "remote": "git@example.com:team/shared-lib.git", "provider": "none", "defaultBranch": "main" },
    { "name": "orders-api", "path": "/home/brian/src/orders-api", "provider": "github", "defaultBranch": "main" }
  ],
  "groves": [
    { "name": "feature-x", "created": "2026-12-17T22:00:00Z", "repos": ["shared-lib", "orders-api"] }
  ]
}
```

**Rules**

- Writes are atomic: write a temp file, then rename.
- A lock file prevents two arb processes from writing at once; a second process waits briefly, then fails with exit code 6.
- `forest.json` records intent only. Branch names, ahead and behind counts, and PR state are read live from git and never cached as truth, so `arb forest rebuild` can recreate the file from the folders on disk.
- An unknown `schemaVersion` fails with a message that names the file and the version arb expects.

* `forest.json` stays the source of truth. If the picker later needs cached git or PR status, arb may add an optional `cache.db` (SQLite) that it can delete and rebuild at any time. That is not part of v1.

## Exit codes and errors

Exit codes are part of the API and stay stable within a major version. Each error has a short kebab-case `code` (used in JSON), a one-line message, and a `hint` naming the next command to try.

| Exit | Meaning | Example `code` |
| --- | --- | --- |
| 0 | Success, including no-ops |  |
| 1 | Unexpected error | `internal` |
| 2 | Usage error or ambiguous match without a TTY | `bad-usage`, `ambiguous-match` |
| 3 | Target already exists | `grove-exists`, `repo-exists` |
| 4 | Refused for safety | `dirty-tree`, `unpushed-commits` |
| 5 | A git operation failed or stopped on a conflict | `sync-conflict`, `git-failed` |
| 6 | State file is locked by another arb process | `state-locked` |
| 7 | Grove, repository, or path not found | `grove-not-found`, `repo-missing` |

**Error message rules**

- Say what happened, then what to do: `orders-api has 3 uncommitted files, so feature-x was not pruned. Commit or stash them, then run arb prune again.`
- Name the tree and path involved.
- Never print raw exception text or stack traces unless `--verbose` is set.
- Messages go to stderr; with `--json`, the error object goes to stdout as defined in the JSON contract.

## Decisions from review

- **Forest root:** a folder arb owns, with groves at `<root>/<key>/<repo>`. Source repositories stay where they are and are registered by path.
- **Sync:** `arb sync` fetches and fast-forwards only, and `arb rebase` handles diverged trees (AC-D1, AC-D2), modeled on gh stack.
- **herdr:** the integration lives in this repository under `integrations/herdr`, versioned with arb.
- **Ecosystem:** herdr is the only first-class integration. lazygit, issue trackers, and other tools are extensions or recipes, so core has no lazygit code.
- **Still open:** how the interactive views are built. Writing a small terminal layer directly (raw input, mouse reporting, redraw) keeps dependencies minimal, while a TUI library saves time. Whatever is chosen must satisfy AC-Q7 and AC-Q8 on all three platforms. *(Resolved in practice: the views are built on XenoAtom.Terminal.UI, which is source-generated and AOT-safe; the shared `ArbUi.Run` harness owns termios snapshot/restore, mouse toggles, and Ctrl+C/SIGTERM handling for every view.)*
- **IDE:** with none configured, `arb open` detects installed IDEs, asks once, and saves the choice to `config.toml`.
- **Prune:** merged-PR groves with local commits are listed as unsafe and skipped by default (AC-P6).
- **Daemon:** none in v1. Status reads live git, with an optional disposable cache later (AC-Q6).
- **Git:** minimum version 2.30 (AC-Q5).
- **Solution files:** a combined `.sln` is not a first-class feature. The Aspire recipe covers it, since an agent can build the AppHost and a solution that includes the grove’s projects.
