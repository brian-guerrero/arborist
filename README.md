# Arborist (`arb`)

[![CI](https://github.com/brian-guerrero/arborist/actions/workflows/release.yml/badge.svg)](https://github.com/brian-guerrero/arborist/actions/workflows/release.yml)

**arb** manages a forest of git repositories and groves: one folder per feature holding a git worktree for every repository the feature touches. It makes starting, switching between, checking, and cleaning up multi-repo feature work take seconds — and never lose work.

![Domain model: a forest registers repositories once; each grove holds one tree (worktree) per repository, on a branch named for the grove](images/chart-d5dbb4e61dbd7033.png)

| Term | Meaning |
| --- | --- |
| **Forest** | The registry of repositories, plus the root folder that holds groves |
| **Repository** | An existing git clone, registered by path or URL (any git remote works) |
| **Grove** | One feature: a folder under the forest root, named for its key (a ticket id, or any text) |
| **Tree** | A git worktree of one repository inside a grove |

A grove for ticket `t-90` across two repositories looks like:

```
~/forest/
└── t-90/                 # branch: t-90, created from each repo's default branch
    ├── shared-lib/       # worktree of shared-lib
    └── orders-api/       # worktree of orders-api
```

arb is a single Native AOT binary — no runtime, no background daemon, cold start under 100 ms. It needs only git ≥ 2.30; `gh`, IDEs, and everything else are optional and detected at run time. Safety is a contract, not a suggestion: `prune` is a dry run by default, nothing destructive happens without an explicit `--apply`/`--force` flag, and stdout stays machine-parseable (human messages go to stderr).

> **Status:** early stage (v0.0.x). The command surface is implemented and exercised by [CI smoke tests](.github/workflows/release.yml) and the tests in [`tests/Arborist.Tests`](tests/Arborist.Tests/). The full acceptance criteria — including the first-class herdr integration — are defined and tracked in [Arborist-ACs.md](Arborist-ACs.md).

## Install

### Linux & macOS (script)

```bash
curl -fsSL https://raw.githubusercontent.com/brian-guerrero/arborist/main/install.sh | bash
```

The script detects your platform, downloads the right binary from the latest GitHub release, installs it to `~/.local/bin` (or `$XDG_BIN_HOME`), and prints the next steps. Options go after `bash -s --`:

| Option | Effect |
| --- | --- |
| `--bin <dir>` | Install somewhere else (e.g. `/usr/local/bin`; rerun with `sudo`) |
| `--version <tag>` | Install a specific release, e.g. `v0.0.1` (default: `latest`) |
| `--help` | Show usage |

### Manual download

Each release carries prebuilt, self-contained binaries:

| Platform | Asset |
| --- | --- |
| Linux x64 | `arb-linux-x64.tar.gz` |
| Linux arm64 | `arb-linux-arm64.tar.gz` |
| macOS Apple Silicon | `arb-osx-arm64.tar.gz` |
| macOS Intel | `arb-osx-x64.tar.gz` |
| Windows x64 | `arb-win-x64.zip` |

Extract the archive, rename the binary to `arb` (`arb.exe` on Windows), `chmod +x` it, and put it on your `PATH`. No .NET runtime is required.

### Build from source

Requires the .NET SDK pinned by [`global.json`](global.json) (11.0.101) and a C toolchain for Native AOT (clang or gcc with dev headers).

```bash
git clone https://github.com/brian-guerrero/arborist.git
cd arborist
dotnet publish src/Arborist.CLI/Arborist.CLI.csproj \
  -c Release -r linux-x64 --self-contained true /p:PublishAot=true
# binary: src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb
```

Swap `-r linux-x64` for `linux-arm64`, `osx-arm64`, `osx-x64`, or `win-x64`. For a quick non-AOT build during development, plain `dotnet build` works too.

## Quick start

```bash
# 1. Register the repositories you work across (any git remote; GitHub/GitLab/Azure detected)
arb forest add ~/src/shared-lib
arb forest add ~/src/orders-api

# ...or scan a folder of clones and confirm each one
arb init ~/src

# 2. One-time shell integration (bash shown; zsh, fish, pwsh also supported)
echo 'eval "$(arb init bash)"' >> ~/.bashrc && exec $SHELL

# 3. Start a grove: one worktree per repository, all on branch t-90
arb new t-90 "Retry backoff" --repos shared-lib,orders-api

# 4. Jump around
arb go t-90                    # cd into the grove (via the shell wrapper)
arb go -                        # back to the previous grove
arb path t-90 shared-lib        # print one tree's directory (pure stdout, for scripts)

# 5. See everything at a glance
arb status                      # branch, ahead/behind, dirty files, PR state
arb                             # same, interactive on a TTY

# 6. Pull the default branch into every tree (fetch + fast-forward only)
arb sync t-90

# 7. Done with it? prune lists candidates first; --apply actually removes
arb prune
arb prune --apply
```

Grove keys are flexible: letters, digits, `.`, `_`, `-` all work, and matching is forgiving — `t90`, `T-90`, and `t-090` all reach the same grove (a digit run must match in full, so `t9` never matches `t90`). `arb go` with no argument opens a fuzzy picker.

## Commands

| Command | Purpose |
| --- | --- |
| `arb forest add <path\|url>` | Register a repository; detects its default branch |
| `arb forest list` | List registered repositories |
| `arb forest remove <repo>` | Unregister (never deletes files) |
| `arb forest rebuild` | Rebuild `forest.json` from disk if it is lost |
| `arb init [dir]` | Scan a directory and register the repos found (`--yes` = all) |
| `arb new <key> [slug]` | Create a grove (`--repos a,b`, `--from <branch>`) |
| `arb grove add\|remove <grove> <repo>` | Change a grove's repositories |
| `arb grove meta get\|set <grove> <name> [value]` | Read/write grove metadata (ticket URL, issue id, …) |
| `arb grove retitle <grove> <slug>` | Change a grove's title |
| `arb status [grove]` | One screen: branch, ahead/behind, dirty files, PR state |
| `arb` | Interactive status view (on a TTY) |
| `arb go [grove]` | Change directory (needs shell integration); `-` = previous |
| `arb path <grove> [repo]` | Print one absolute directory, nothing else |
| `arb open [grove]` | Open the grove in your IDE (`--ide`, `--herdr`) |
| `arb sync [grove]` | Fetch + fast-forward every tree; never rewrites history, never pushes |
| `arb rebase [grove]` | Rebase each tree onto its default branch (`--continue`, `--abort`) |
| `arb prune` | Remove finished groves — dry run by default (`--apply`, `--keep-branch`, `--older-than`); in the review, `f` forces a tree with uncommitted or unpushed work |
| `arb undo` | Restore the trees removed by the most recent prune, with the uncommitted files of forced ones |
| `arb prompt` | Short shell-prompt segment, e.g. `t-90 ↑2 ●1` |
| `arb doctor` | Check git version, providers, shell integration, skill freshness |
| `arb skill install\|update\|uninstall` | Manage the bundled Claude skill (`--project` for the repo) |
| `arb ext install\|link\|list\|enable\|disable\|remove\|trust` | Manage extensions |
| `arb x <extension> <command>` | Run an extension command |

Global options on every command: `--json`, `--quiet`, `--no-color`; commands that change disk state also accept `--dry-run`. Grove and repository arguments accept unique prefixes; an ambiguous match opens a picker on a TTY and fails with exit 2 otherwise. Commands never prompt when stdin is not a TTY.

## Shell integration

A child process cannot change its parent shell's directory, so `arb go` relies on a tiny wrapper that `arb init <shell>` prints. The wrapper intercepts only `arb go` and `arb cd`, runs the real binary, then calls the shell's own `cd`; everything else passes through untouched. Tab completion for grove and repository names is included.

```bash
# bash
echo 'eval "$(arb init bash)"' >> ~/.bashrc
# zsh
echo 'eval "$(arb init zsh)"' >> ~/.zshrc
# fish
echo 'arb init fish | source' >> ~/.config/fish/config.fish
# PowerShell
Add-Content $PROFILE 'arb init pwsh | Out-String | Invoke-Expression'
```

For your prompt, `arb prompt` prints a short segment and nothing at all outside a grove (in under 50 ms):

```bash
PS1='$(arb prompt) \$ '
```

## Output contract

Every read command accepts `--json` and prints one JSON document to stdout with a `schemaVersion`; property names are camelCase, paths are absolute, timestamps are ISO 8601 UTC. Human-readable messages go to stderr, so pipes keep working.

```json
{
  "schemaVersion": 1,
  "forest": "/home/you/forest",
  "groves": [
    {
      "name": "t-90",
      "path": "/home/you/forest/t-90",
      "state": "active",
      "trees": [
        { "repo": "shared-lib", "branch": "t-90", "ahead": 2, "behind": 0, "dirtyFiles": 0,
          "pr": { "provider": "github", "number": 41, "state": "open" }, "pruneCandidate": null }
      ]
    }
  ],
  "warnings": []
}
```

Errors with `--json` print `{ "schemaVersion": 1, "error": { "code", "message", "hint" } }` and a stable exit code:

| Exit | Meaning |
| --- | --- |
| 0 | Success, including no-ops |
| 1 | Unexpected error (`internal`) |
| 2 | Usage error or ambiguous match without a TTY (`bad-usage`) |
| 3 | Target already exists (`grove-exists`) |
| 4 | Refused for safety (`dirty-tree`, `unpushed-commits`) |
| 5 | A git operation failed or stopped on a conflict (`git-failed`) |
| 6 | State file locked by another arb process (`state-locked`) |
| 7 | Grove, repository, or path not found (`grove-not-found`) |

Error messages say what happened and what to do next — `orders-api has 3 uncommitted files, so t-90 was not pruned. Commit or stash them, then run arb prune again.` — and never dump stack traces unless `--verbose` is set.

## Configuration

Hand-edited TOML at `~/.config/arborist/config.toml` (or `%APPDATA%\arborist\` on Windows; `ARBORIST_HOME` overrides). `forest.json` next to it is written only by arb and records registered repositories and groves. Writes are atomic and locked between processes; if you ever lose `forest.json`, `arb forest rebuild` recreates it from disk.

```toml
# ~/.config/arborist/config.toml
schema_version = 1

[forest]
root = "~/forest"          # where groves live

[groves]
folder_slug = false        # true names grove folders <key>-<slug>
branch_pattern = "{key}"   # {slug} is also available
stale_days = 30             # prune lists groves idle longer than this

[open]
ide = "zed"                 # zed | code | rider | any command; detected if unset

[ui]
mouse = true                # click/scroll in interactive views; --no-mouse overrides
```

## Optional integrations

Everything here is detected at run time; a missing tool disables its feature and `arb doctor` says so. arb runs with only git installed.

| Tool | What you get |
| --- | --- |
| [`gh`](https://cli.github.com/) | PR and CI state in `arb status`, read via `gh --json`; otherwise plain git |
| [herdr](https://herdr.dev) | First-class: `arb new`/`arb open --herdr` create (or focus) a workspace named for the grove key — one terminal pane per tree plus a live status pane — and `arb prune` closes it. The [`integrations/herdr`](integrations/herdr/README.md) plugin adds the status and picker panes, arb actions, `arborist://grove/<key>` links, and worktree registration. |
| Any IDE | `arb open` writes a `.code-workspace` into the grove folder and launches it — never inside a repository, so it never pollutes `git status` |
| An agent CLI | `--summarize-cmd "<command>"` pipes status to it; off by default |

### herdr

With herdr installed and a server running, groves get their workspace automatically
(`[herdr] enabled = "auto"` in `config.toml`; `"never"` turns it all off). Link the
plugin for the panes and actions:

```bash
herdr plugin link <arborist-checkout>/integrations/herdr   # or, from GitHub:
herdr plugin install <owner>/arborist/integrations/herdr
```

The plugin needs `jq`. `arb doctor` reports the plugin, the server, and herdr itself;
without any of them, every arb command works unchanged.

### Claude skill

`arb skill install` writes an always-version-matched Claude skill to `~/.claude/skills/arborist` (`.claude/skills/arborist` with `--project`) that teaches an agent the safe workflow: `--json` for reads, prune dry-run first, never `--force`. `arb doctor` warns when the installed skill is older than the binary.

### Extensions

Extensions are external programs in any language, declared in an `arborist-extension.toml` manifest with argv commands and lifecycle hooks (`grove.created`, `grove.pruning`, …). arb's CLI is their API — there is no SDK. `arb ext install <path|git-url>` shows what an extension would run and asks before enabling it; extensions that come from a shared forest folder never run until `arb ext trust`. With every extension disabled, all core commands work unchanged.

## Development

```bash
dotnet build src/Arborist.CLI/Arborist.CLI.csproj        # quick local build
dotnet publish src/Arborist.CLI/Arborist.CLI.csproj -c Release -r linux-x64 \
  --self-contained true /p:PublishAot=true                # what CI ships
./update.sh                                               # install the publish output over the arb on PATH
```

`update.sh` is the local counterpart to `install.sh`: it copies the published Native AOT binary to `~/.local/bin` (or `$XDG_BIN_HOME`, overridable with `--bin`) — instant, and atomic. `--build` also runs `dotnet publish` first.

- .NET 11, SDK pinned by `global.json`; packages managed centrally in `Directory.Packages.props`.
- Native AOT with trim/AOT analyzers on — a warning fails the build; the only third-party dependencies are `Tomlyn` (source-generated) and `XenoAtom.Terminal.UI`.
- `dotnet test` runs the tests in throwaway forests that cannot reach your desktop, editor, or herdr session. Set `ARB` to test a published binary, startup budgets included; `tests/sandbox.sh shell` opens an isolated shell with a demo forest to try arb in.

```bash
dotnet test tests/Arborist.Tests/Arborist.Tests.csproj
ARB=$PWD/src/Arborist.CLI/bin/Release/net11.0/linux-x64/publish/arb \
  dotnet test tests/Arborist.Tests/Arborist.Tests.csproj
```

- CI ([`.github/workflows/release.yml`](.github/workflows/release.yml)) builds and smoke-tests all five RIDs and runs the tests on Linux on every push, and attaches the binaries to `v*` tag releases.

The authoritative product spec — every acceptance criterion, the full JSON schema, and the exit-code contract — is [Arborist-ACs.md](Arborist-ACs.md).

## Troubleshooting

- **The binary won't start on Linux** — prebuilt binaries need a recent glibc (they are compiled on current Ubuntu runners). On an older distro, build from source as shown above.
- **`arb go` doesn't change directory** — the shell wrapper isn't installed; run `arb init <shell>` and source it. `arb doctor` reports this too.
- **A platform's archive is missing from a release** — its CI leg failed; build from source or [open an issue](https://github.com/brian-guerrero/arborist/issues).
- **Exit code 6** — another arb process is writing state; it waits briefly, so just retry.
- Anything else: run `arb doctor` and read the hint it prints.
