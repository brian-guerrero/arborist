# AGENTS.md (Arborist / `arb`)

## What this repo is
- Early-stage .NET CLI/TUI for "Arborist" (`arb`) — a forest/grove/worktree manager (see `Arborist-ACs.md` for the authoritative product spec and stable AC IDs).
- Current code is a skeleton only: `src/Arborist.CLI` (console app) with a XenoAtom.Terminal.UI menu demo in `Program.cs`; most ACs are not implemented yet. Don't assume features exist beyond what's in code.

## Build / run
- SDK pinned by `global.json` to `11.0.101` (net11.0). Use the repo's `dotnet`/SDK.
- Restore/build: `dotnet build src/Arborist.CLI/Arborist.CLI.csproj -c Debug`
- Run: `dotnet run --project src/Arborist.CLI/Arborist.CLI.csproj`
- Solution: `Arborist.slnx` (includes `src/Arborist.CLI/Arborist.CLI.csproj`). No tests/CI workflows exist yet.

## Project conventions / constraints
- Central package management is enabled (`Directory.Packages.props`, `ManagePackageVersionsCentrally=true`). Add package versions in `Directory.Packages.props` and reference with `PackageReference` (no `Version` in csproj).
- `Directory.Build.props` is minimal; `.editorconfig` defines C# style (file-scoped namespaces, 4-space indent, usings outside namespace, `System` first). Follow `.editorconfig`.
- CLI publishes/runs as a Native AOT target (`PublishAot=true`, `InvariantGlobalization=true` in the CLI csproj). Spec requires Native AOT/trim-clean, cross-platform (Linux/macOS/Windows), no runtime reflection; prefer source-gen-friendly/AOT-safe dependencies (AC-Q1/Q7).
- TUI uses `XenoAtom.Terminal.UI` (see `Program.cs` for the current pattern: `Terminal.Run` + `State<T>`/controls). Any TUI choice must satisfy AC-Q7/Q8 (mouse support rules, terminal restored on exit/error/Ctrl+C).
- Product/contract constraints that matter when implementing (from `Arborist-ACs.md`): binary name `arb`; `--json`/`--quiet`/`--no-color` on commands; stdout is machine-parseable (human/progress to stderr); stable exit codes/error shape; safety-first (no destructive action without explicit `force` flag; prune dry-run by default); no background daemon; only `git` required (gh/herdr/IDEs optional).
- When adding features, align names/behavior/JSON schema with `Arborist-ACs.md` (AC IDs are stable). Don't invent alternative CLI shapes.
