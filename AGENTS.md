# AGENTS.md (Arborist / `arb`)

## What this repo is
- Early-stage .NET CLI/TUI for "Arborist" (`arb`) — a forest/grove/worktree manager (see `Arborist-ACs.md` for the authoritative product spec and stable AC IDs).
- The core CLI is implemented (forest, groves, navigation, status, prune, sync/rebase, open, extensions, skill, doctor) with interactive TUI views on XenoAtom.Terminal.UI: the grove picker (incremental filter + dirty badges), the new-grove repo selection, the prune review (all groves/trees, per-tree and per-grove ticks, locked unsafe rows, typed confirmation), and the status dashboard (actions, copy-path, watch, async PR fill-in). The first-class herdr integration (AC-O3, AC-H1–H8) is also implemented: `src/Arborist.CLI/Herdr/HerdrCli.cs` owns the arb side (focus-or-create workspace per grove, pane splits, status pane, close-on-prune, doctor checks — all warning-only, AC-H8), and `integrations/herdr/` is the herdr plugin (POSIX sh scripts calling `arb` as their API: status/picker panes, actions, `arborist://grove/<key>` link handlers, `worktree.created` → `arb forest add`). Behavior tests live in `tests/*.sh` (pty-based for interactive views); run them against the published AOT binary. `tests/ac-responsive.sh` uses tmux to check real screens at several sizes and with slow fake `git`/`gh` (skips without tmux). Views share `Ui/ViewLayout.cs` for sizing and row fitting; never run git or a process on the UI thread, post results back with `App.Post` instead (AC-Q10/Q11). `tests/ac-herdr.sh` runs live only (skips where herdr/jq are absent); every other suite points `HERDR_SESSION` at a serverless session so the herdr lifecycle stays inert.

## Build / run
- SDK pinned by `global.json` to `11.0.101` (net11.0). Use the repo's `dotnet`/SDK.
- Restore/build: `dotnet build src/Arborist.CLI/Arborist.CLI.csproj -c Debug`
- Run: `dotnet run --project src/Arborist.CLI/Arborist.CLI.csproj`
- Solution: `Arborist.slnx` (includes `src/Arborist.CLI/Arborist.CLI.csproj`). Tests are the shell scripts in `tests/` (publish first: `dotnet publish src/Arborist.CLI/Arborist.CLI.csproj -c Release`, then run each `tests/*.sh`); CI is `.github/workflows/release.yml` (publish + smoke tests per platform).

## Project conventions / constraints
- Central package management is enabled (`Directory.Packages.props`, `ManagePackageVersionsCentrally=true`). Add package versions in `Directory.Packages.props` and reference with `PackageReference` (no `Version` in csproj).
- `Directory.Build.props` is minimal; `.editorconfig` defines C# style (file-scoped namespaces, 4-space indent, usings outside namespace, `System` first). Follow `.editorconfig`.
- CLI publishes/runs as a Native AOT target (`PublishAot=true`, `InvariantGlobalization=true` in the CLI csproj). Spec requires Native AOT/trim-clean, cross-platform (Linux/macOS/Windows), no runtime reflection; prefer source-gen-friendly/AOT-safe dependencies (AC-Q1/Q7).
- TUI uses `XenoAtom.Terminal.UI` (see `Program.cs` for the current pattern: `Terminal.Run` + `State<T>`/controls). Any TUI choice must satisfy AC-Q7/Q8 (mouse support rules, terminal restored on exit/error/Ctrl+C).
- Product/contract constraints that matter when implementing (from `Arborist-ACs.md`): binary name `arb`; `--json`/`--quiet`/`--no-color` on commands; stdout is machine-parseable (human/progress to stderr); stable exit codes/error shape; safety-first (no destructive action without explicit `force` flag; prune dry-run by default); no background daemon; only `git` required (gh/herdr/IDEs optional).
- When adding features, align names/behavior/JSON schema with `Arborist-ACs.md` (AC IDs are stable). Don't invent alternative CLI shapes.
