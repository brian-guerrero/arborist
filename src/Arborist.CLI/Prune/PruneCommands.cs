using System.Text.Json;
using System.Text.Json.Serialization;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Prune;

internal sealed class UndoEntry
{
    [JsonPropertyName("grove")]
    public string Grove { get; set; } = string.Empty;

    [JsonPropertyName("repo")]
    public string Repo { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("branch")]
    public string Branch { get; set; } = string.Empty;

    [JsonPropertyName("repoRoot")]
    public string? RepoRoot { get; set; }

    [JsonPropertyName("commit")]
    public string? Commit { get; set; }
}

internal sealed class UndoDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("removed")]
    public List<UndoEntry> Removed { get; set; } = [];
}

internal sealed class PruneResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; init; }

    [JsonPropertyName("removed")]
    public List<string> Removed { get; init; } = [];

    [JsonPropertyName("skipped")]
    public List<PruneSkipped> Skipped { get; init; } = [];

    [JsonPropertyName("candidates")]
    public List<PruneCandidate> Candidates { get; init; } = [];

    [JsonPropertyName("partial")]
    public List<string> Partial { get; init; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

internal sealed record PruneCandidate
{
    [JsonPropertyName("grove")]
    public string Grove { get; init; } = string.Empty;

    [JsonPropertyName("repo")]
    public string Repo { get; init; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("branch")]
    public string Branch { get; init; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; init; } = string.Empty;

    [JsonPropertyName("safe")]
    public bool Safe { get; init; }
}

internal sealed class PruneSkipped
{
    [JsonPropertyName("grove")]
    public string Grove { get; init; } = string.Empty;

    [JsonPropertyName("repo")]
    public string Repo { get; init; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("why")]
    public string Why { get; init; } = string.Empty;
}

[JsonSerializable(typeof(UndoDocument))]
[JsonSerializable(typeof(PruneResult))]
internal partial class PruneJsonContext : JsonSerializerContext;

internal static class PruneCommands
{
    public static int Prune(CliOptions options, ArboristConfig config)
    {
        bool apply = options.Has("--apply") && !options.DryRun;
        bool keepBranch = options.Has("--keep-branch");
        bool forceLocalCommits = options.Has("--force-local-commits");
        bool offline = options.Has("--offline");
        TimeSpan staleAge = ParseOlderThan(options.Value("--older-than"), config.Groves.StaleDays);

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();

        // The full review model: every grove, every tree, with its prune reason and lock state.
        // On a TTY the review opens first and evaluates the trees in the background.
        List<PruneGroveModel> groves = [];

        List<string> removed = [];
        List<PruneSkipped> skipped = [];
        List<string> partial = [];
        List<string> warnings = [];
        List<UndoEntry> undoEntries = [];

        // AC-Q8: the review screen replaces the dry-run listing on a TTY. Without --apply it
        // stays a dry run: the typed 'y' only shows the plan (AC-P1); with --apply the typed
        // 'y' removes exactly the ticked trees.
        bool interactive = document.Groves.Any(g => g.Repos.Count > 0)
            && !options.Has("--yes")
            && Ui.ArbUi.CanPrompt(options);

        HashSet<string>? approved = null;
        if (interactive)
        {
            // The user sees progress here, so PR lookups may take longer than in a script.
            approved = Ui.PruneReview.Show(
                progress => groves = BuildGroveModels(document, config, staleAge, offline, forceLocalCommits, prTimeoutMs: 5000, progress),
                dryRun: !apply,
                options,
                config);
            if (approved is null)
            {
                OutputWriter.WriteMessage("Prune cancelled.", options.Quiet);
                return 0;
            }

            if (!apply)
            {
                PrintPlan(groves, approved, options);
                return 0;
            }
        }
        else
        {
            groves = BuildGroveModels(document, config, staleAge, offline, forceLocalCommits);

            // Non-interactive JSON/text contract: locked candidates, and trees that could not be
            // checked, are reported as skipped.
            foreach (PruneTreeModel tree in groves.SelectMany(g => g.Trees).Where(t => t.Unknown || (t.Candidate && t.Locked)))
            {
                skipped.Add(new PruneSkipped
                {
                    Grove = tree.Grove,
                    Repo = tree.Repo,
                    Path = tree.Path,
                    Why = SkipWhy(tree),
                });
            }
        }

        List<PruneCandidate> candidates = groves
            .SelectMany(g => g.Trees)
            .Where(t => t.Candidate)
            .Select(ToCandidate)
            .ToList();

        if (apply)
        {
            if (approved is not null)
            {
                // Interactive: remove exactly the ticked trees; a grove folder goes when its
                // last tree goes, and the remaining trees stay (the user picked the subset).
                ApplyApproved(document, config, groves, approved, keepBranch, forceLocalCommits, removed, skipped, partial, warnings, undoEntries);
            }
            else
            {
                // Non-interactive: AC-P3 — a grove is removed only when all its trees are
                // removable; otherwise it is left intact and reported as partial.
                ApplyWholeGroves(document, config, groves, keepBranch, removed, skipped, partial, warnings, undoEntries);
            }
        }

        if (apply && removed.Count > 0)
        {
            SaveState(store, document, config, groves, removed, undoEntries);
        }

        WriteOutput(options, apply, interactive, candidates, removed, skipped, partial, warnings);
        return 0;
    }

    public static int Undo(CliOptions options, ArboristConfig config)
    {
        string undoPath = Path.Combine(StateStore.ResolveHome(), "undo.json");
        if (!File.Exists(undoPath))
        {
            throw new ArbException(
                "internal",
                "There is no recorded prune to undo.",
                "Run arb prune --apply first.",
                1);
        }

        UndoDocument undo = JsonSerializer.Deserialize(File.ReadAllText(undoPath), PruneJsonContext.Default.UndoDocument)
            ?? new UndoDocument();

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        List<string> restored = [];
        List<string> warnings = [];

        foreach (UndoEntry entry in undo.Removed)
        {
            GroveEntry? grove = document.Groves.FirstOrDefault(g => string.Equals(g.Name, entry.Grove, StringComparison.Ordinal));
            if (grove is null)
            {
                grove = new GroveEntry
                {
                    Name = entry.Grove,
                    Created = DateTime.UtcNow.ToString("O"),
                    Repos = [],
                };
                document.Groves.Add(grove);
            }

            string repoRoot = entry.RepoRoot
                ?? document.Repos.FirstOrDefault(r => string.Equals(r.Name, entry.Repo, StringComparison.OrdinalIgnoreCase))?.Path
                ?? entry.Path;
            if (Directory.Exists(entry.Path))
            {
                warnings.Add($"Skipped {entry.Path}: folder already exists.");
                continue;
            }

            if (!Directory.Exists(repoRoot))
            {
                warnings.Add($"Skipped {entry.Path}: repository '{entry.Repo}' is missing at {repoRoot}.");
                continue;
            }

            GitResult branchCheck = GitCli.RunToEnd(repoRoot, "show-ref", "--verify", "--quiet", $"refs/heads/{entry.Branch}");
            GitResult add;
            if (branchCheck.ExitCode == 0)
            {
                add = GitCli.RunToEnd(repoRoot, "worktree", "add", entry.Path, entry.Branch);
            }
            else if (!string.IsNullOrWhiteSpace(entry.Commit))
            {
                add = GitCli.RunToEnd(repoRoot, "worktree", "add", "-b", entry.Branch, entry.Path, entry.Commit);
            }
            else
            {
                warnings.Add($"Skipped {entry.Path}: branch '{entry.Branch}' no longer exists.");
                continue;
            }

            if (add.ExitCode != 0)
            {
                warnings.Add($"Could not restore {entry.Path}: {GitCli.ErrorLine(add.StdErr)}");
                continue;
            }

            if (!grove.Repos.Contains(entry.Repo, StringComparer.OrdinalIgnoreCase))
            {
                grove.Repos.Add(entry.Repo);
            }

            restored.Add(entry.Path);
        }

        store.Save(document);
        File.Delete(undoPath);

        string message = $"Restored {restored.Count} tree(s) from the last prune.";
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new SimpleResult { Message = message, Warnings = warnings },
                ArboristJsonContext.Default.SimpleResult);
        }
        else
        {
            OutputWriter.WriteMessage(message, options.Quiet);
            foreach (string warning in warnings)
            {
                OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
            }
        }

        return 0;
    }

    /// <summary>
    /// Evaluates every tree of every grove in parallel (mirroring the status build) and returns
    /// the groves in forest order with each tree's prune reason and lock state.
    /// </summary>
    private static List<PruneGroveModel> BuildGroveModels(
        ForestDocument document,
        ArboristConfig config,
        TimeSpan staleAge,
        bool offline,
        bool forceLocalCommits,
        int prTimeoutMs = 400,
        Action<int, int>? progress = null)
    {
        List<(GroveEntry Grove, string RepoName)> items = document.Groves
            .Where(g => g.Repos.Count > 0)
            .SelectMany(g => g.Repos.Select(r => (g, r)))
            .ToList();

        int done = 0;
        progress?.Invoke(0, items.Count);
        Dictionary<(string Grove, string Repo), PruneTreeModel> evaluated = items
            .AsParallel()
            .WithDegreeOfParallelism(Math.Min(8, Math.Max(1, items.Count)))
            .Select(item =>
            {
                PruneTreeModel model;
                try
                {
                    model = EvaluateTree(document, config, item.Grove, item.RepoName, staleAge, offline, forceLocalCommits, prTimeoutMs);
                }
                catch (ArbException error)
                {
                    model = UnknownTree(document, config, item.Grove, item.RepoName, error);
                }

                progress?.Invoke(Interlocked.Increment(ref done), items.Count);
                return (Key: (item.Grove.Name, item.RepoName), Model: model);
            })
            .ToDictionary(x => x.Key, x => x.Model);

        List<PruneGroveModel> groves = [];
        foreach (GroveEntry grove in document.Groves.Where(g => g.Repos.Count > 0))
        {
            groves.Add(new PruneGroveModel
            {
                Name = grove.Name,
                Slug = grove.Slug,
                Path = ForestPaths.GrovePath(document, config, grove),
                Trees = grove.Repos
                    .Select(r => evaluated.TryGetValue((grove.Name, r), out PruneTreeModel? model)
                        ? model
                        : MissingTree(document, config, grove, r))
                    .ToList(),
            });
        }

        return groves;
    }

    private static PruneTreeModel EvaluateTree(
        ForestDocument document,
        ArboristConfig config,
        GroveEntry grove,
        string repoName,
        TimeSpan staleAge,
        bool offline,
        bool forceLocalCommits,
        int prTimeoutMs)
    {
        string treePath = ForestPaths.TreePath(document, config, grove, repoName);
        RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));
        TreeInfo? info = GitCli.ReadTreeInfo(treePath, repo?.DefaultBranch);
        if (info is null)
        {
            return MissingTree(document, config, grove, repoName);
        }

        PrInfo? pr = offline ? null : Status.StatusCommands.TryReadPr(repo, info.Branch, prTimeoutMs);
        Landed landed = ReadLanded(repo, info.Branch);
        bool mergedSignal = pr?.State == "merged" || landed != Landed.No;

        string reason = string.Empty;
        if (mergedSignal && info.Ahead > 0 && !forceLocalCommits)
        {
            reason = "unsafe";
        }
        else if (pr?.State is "merged" or "closed")
        {
            reason = pr.State == "merged" ? "merged" : "pr-closed";
        }
        else if (landed == Landed.Whole)
        {
            reason = "merged";
        }
        else if (IsStale(treePath, staleAge))
        {
            reason = "stale";
        }

        // Locks (AC-P2, AC-P6, AC-Q2): the review refuses to tick a tree whose removal could
        // lose work, and says which flag or command unlocks it.
        bool locked = false;
        string lockWhy = string.Empty;
        string unlockHint = string.Empty;
        if (info.DirtyFiles > 0)
        {
            locked = true;
            lockWhy = $"has {info.DirtyFiles} uncommitted file(s)";
            unlockHint = $"commit or stash them, or run: arb grove remove {grove.Name} {repoName} --force";
        }
        else if (info.Ahead > 0 && !(mergedSignal && forceLocalCommits))
        {
            locked = true;
            if (mergedSignal)
            {
                lockWhy = $"merged but has {info.Ahead} local commit(s)";
                unlockHint = "rerun with --force-local-commits";
            }
            else
            {
                lockWhy = $"has {info.Ahead} unpushed commit(s)";
                unlockHint = $"push them, or run: arb grove remove {grove.Name} {repoName} --force";
            }
        }

        return new PruneTreeModel
        {
            Grove = grove.Name,
            Repo = repoName,
            Path = treePath,
            Branch = info.Branch,
            Ahead = info.Ahead,
            Behind = info.Behind,
            DirtyFiles = info.DirtyFiles,
            Reason = reason,
            Locked = locked,
            LockWhy = lockWhy,
            UnlockHint = unlockHint,
        };
    }

    private static PruneTreeModel MissingTree(ForestDocument document, ArboristConfig config, GroveEntry grove, string repoName)
        => new()
        {
            Grove = grove.Name,
            Repo = repoName,
            Path = ForestPaths.TreePath(document, config, grove, repoName),
            Branch = string.Empty,
            Ahead = 0,
            Behind = 0,
            DirtyFiles = 0,
            Reason = "missing",
            Locked = false,
            LockWhy = string.Empty,
            UnlockHint = string.Empty,
        };

    /// <summary>A tree that git could not report on in time: listed, but never removable.</summary>
    private static PruneTreeModel UnknownTree(ForestDocument document, ArboristConfig config, GroveEntry grove, string repoName, ArbException error)
        => new()
        {
            Grove = grove.Name,
            Repo = repoName,
            Path = ForestPaths.TreePath(document, config, grove, repoName),
            Branch = string.Empty,
            Ahead = 0,
            Behind = 0,
            DirtyFiles = 0,
            Reason = string.Empty,
            Unknown = true,
            Locked = true,
            LockWhy = $"could not be checked: {error.Message.TrimEnd('.')}",
            UnlockHint = "run arb prune again",
        };

    /// <summary>The interactive apply: removes exactly the ticked trees (AC-Q8).</summary>
    private static void ApplyApproved(
        ForestDocument document,
        ArboristConfig config,
        List<PruneGroveModel> groves,
        HashSet<string> approved,
        bool keepBranch,
        bool forceLocalCommits,
        List<string> removed,
        List<PruneSkipped> skipped,
        List<string> partial,
        List<string> warnings,
        List<UndoEntry> undoEntries)
    {
        foreach (PruneGroveModel grove in groves)
        {
            List<PruneTreeModel> selected = grove.Trees.Where(t => approved.Contains(t.Path)).ToList();
            if (selected.Count == 0)
            {
                continue;
            }

            // The review may have been open a while: re-verify each tree right before removal so
            // one that became dirty or gained commits in the meantime is skipped, not lost (AC-P2).
            List<PruneTreeModel> passing = [];
            foreach (PruneTreeModel tree in selected)
            {
                string? skip;
                try
                {
                    skip = ReVerify(document, tree, forceLocalCommits);
                }
                catch (ArbException error)
                {
                    skip = $"{tree.Repo} in {tree.Grove} could not be checked again, so it was not pruned: {error.Message}";
                }

                if (skip is not null)
                {
                    skipped.Add(new PruneSkipped
                    {
                        Grove = tree.Grove,
                        Repo = tree.Repo,
                        Path = tree.Path,
                        Why = skip,
                    });
                }
                else
                {
                    passing.Add(tree);
                }
            }

            if (passing.Count == 0)
            {
                continue;
            }

            bool wholeGrove = passing.Count == grove.Trees.Count;
            if (wholeGrove)
            {
                // AC-X3/X4: a grove.pruning hook can block the removal of this grove.
                RunGroveEvent(document, config, grove, Extensions.ExtensionEvents.GrovePruning, warnings);
            }

            foreach (PruneTreeModel tree in passing)
            {
                RemoveTree(document, tree, keepBranch, removed, warnings, undoEntries);
            }

            if (wholeGrove && grove.Trees.All(t => removed.Contains(t.Path)))
            {
                CleanupGroveFolder(grove, warnings);
                RunGroveEvent(document, config, grove, Extensions.ExtensionEvents.GrovePruned, warnings);

                // AC-H7: a pruned grove's herdr workspace closes; best-effort, never blocks the prune.
                Herdr.HerdrCli.CloseGroveWorkspace(config, grove.Name, warnings);
            }
            else
            {
                partial.Add(grove.Name);
            }
        }
    }

    /// <summary>The non-interactive apply: whole groves only, all-or-nothing (AC-P3).</summary>
    private static void ApplyWholeGroves(
        ForestDocument document,
        ArboristConfig config,
        List<PruneGroveModel> groves,
        bool keepBranch,
        List<string> removed,
        List<PruneSkipped> skipped,
        List<string> partial,
        List<string> warnings,
        List<UndoEntry> undoEntries)
    {
        foreach (PruneGroveModel grove in groves)
        {
            if (!grove.Trees.Any(t => t.Candidate && !t.Locked))
            {
                continue;
            }

            if (grove.Trees.Any(t => !t.Candidate || t.Locked))
            {
                partial.Add(grove.Name);
                continue;
            }

            // AC-X3/X4: a grove.pruning hook can block the removal of this grove.
            RunGroveEvent(document, config, grove, Extensions.ExtensionEvents.GrovePruning, warnings);

            foreach (PruneTreeModel tree in grove.Trees)
            {
                RemoveTree(document, tree, keepBranch, removed, warnings, undoEntries);
            }

            if (grove.Trees.Any(t => removed.Contains(t.Path)))
            {
                CleanupGroveFolder(grove, warnings);
                RunGroveEvent(document, config, grove, Extensions.ExtensionEvents.GrovePruned, warnings);

                // AC-H7: a pruned grove's herdr workspace closes; best-effort, never blocks the prune.
                Herdr.HerdrCli.CloseGroveWorkspace(config, grove.Name, warnings);
            }
        }
    }

    /// <summary>
    /// Re-checks a tree the user ticked, immediately before removal. Returns null when it may be
    /// removed, or the reason it must be skipped (AC-P2: --apply never loses work).
    /// </summary>
    private static string? ReVerify(ForestDocument document, PruneTreeModel tree, bool forceLocalCommits)
    {
        RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, tree.Repo, StringComparison.OrdinalIgnoreCase));
        TreeInfo? info = GitCli.ReadTreeInfo(tree.Path, repo?.DefaultBranch);
        if (info is null)
        {
            return null;
        }

        if (info.DirtyFiles > 0)
        {
            return $"{tree.Repo} in {tree.Grove} has {info.DirtyFiles} uncommitted file(s); it changed after the review, so it was not pruned.";
        }

        if (info.Ahead > 0)
        {
            bool merged = tree.Reason is "merged" or "unsafe"
                || ReadLanded(repo, info.Branch) != Landed.No;
            if (!(merged && forceLocalCommits))
            {
                return $"{tree.Repo} in {tree.Grove} has {info.Ahead} unpushed commit(s); it changed after the review, so it was not pruned.";
            }
        }

        return null;
    }

    /// <summary>Removes one tree's worktree (and its branch, unless --keep-branch) and records
    /// the undo entry. Returns false when git refused, leaving the tree in place.</summary>
    private static bool RemoveTree(
        ForestDocument document,
        PruneTreeModel tree,
        bool keepBranch,
        List<string> removed,
        List<string> warnings,
        List<UndoEntry> undoEntries)
    {
        RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, tree.Repo, StringComparison.OrdinalIgnoreCase));
        string repoRoot = repo?.Path ?? tree.Path;

        // The undo entry needs the head commit before the worktree disappears (AC-P5).
        string? commit = null;
        if (Directory.Exists(tree.Path))
        {
            GitResult head = GitCli.RunToEnd(tree.Path, "rev-parse", "HEAD");
            if (head.ExitCode == 0)
            {
                commit = head.StdOut;
            }
        }

        if (tree.Reason != "missing" && Directory.Exists(tree.Path))
        {
            GitResult remove = GitCli.WorktreeRemove(repoRoot, tree.Path);
            if (remove.ExitCode != 0)
            {
                warnings.Add($"Could not remove {tree.Path}: {GitCli.ErrorLine(remove.StdErr)}");
                return false;
            }
        }

        if (!keepBranch
            && repoRoot != tree.Path
            && tree.Branch.Length > 0
            && !tree.Branch.StartsWith("HEAD", StringComparison.Ordinal))
        {
            GitResult branch = GitCli.RunToEnd(repoRoot, "branch", "-d", tree.Branch);
            if (branch.ExitCode != 0)
            {
                warnings.Add($"Worktree {tree.Path} was removed, but branch {tree.Branch} was kept: {GitCli.ErrorLine(branch.StdErr)}");
            }
        }

        removed.Add(tree.Path);
        undoEntries.Add(new UndoEntry
        {
            Grove = tree.Grove,
            Repo = tree.Repo,
            Path = tree.Path,
            Branch = tree.Branch,
            RepoRoot = repo?.Path,
            Commit = commit,
        });
        return true;
    }

    /// <summary>
    /// Deletes the arb-owned files in a fully pruned grove folder (.arborist metadata and
    /// generated workspace files) and the folder itself when nothing else is left.
    /// </summary>
    private static void CleanupGroveFolder(PruneGroveModel grove, List<string> warnings)
        => Grove.GroveFolder.Cleanup(grove.Path, warnings);

    private static void SaveState(
        StateStore store,
        ForestDocument document,
        ArboristConfig config,
        List<PruneGroveModel> groves,
        List<string> removed,
        List<UndoEntry> undoEntries)
    {
        List<GroveEntry> remaining = [];
        foreach (GroveEntry grove in document.Groves)
        {
            GroveEntry copy = new()
            {
                Name = grove.Name,
                Slug = grove.Slug,
                Created = grove.Created,
                Repos = grove.Repos.Where(r => !removed.Contains(ForestPaths.TreePath(document, config, grove, r))).ToList(),
            };
            if (copy.Repos.Count > 0)
            {
                remaining.Add(copy);
            }
        }

        document.Groves = remaining;
        SaveUndo(store.Home, undoEntries);
        store.Save(document);
    }

    /// <summary>The dry-run plan shown after the typed 'y' on a no-flags prune (AC-P1).</summary>
    private static void PrintPlan(List<PruneGroveModel> groves, HashSet<string> approved, CliOptions options)
    {
        List<PruneTreeModel> selected = groves
            .SelectMany(g => g.Trees)
            .Where(t => approved.Contains(t.Path))
            .ToList();
        if (selected.Count == 0)
        {
            OutputWriter.WriteMessage("Nothing was ticked; the dry run shows no removals.", options.Quiet);
            return;
        }

        foreach (IGrouping<string, PruneTreeModel> group in selected.GroupBy(t => t.Grove))
        {
            PruneGroveModel grove = groves.First(g => g.Name == group.Key);
            string header = grove.Trees.Count == group.Count()
                ? $"Would remove grove {group.Key}:"
                : $"Would remove {group.Count()} of {grove.Trees.Count} tree(s) in grove {group.Key} (the rest stay):";
            OutputWriter.WriteMessage(header, options.Quiet);
            foreach (PruneTreeModel tree in group)
            {
                string reason = tree.Reason.Length > 0 ? tree.Reason : "selected manually";
                OutputWriter.WriteMessage($"  {tree.Repo} ({reason}) {tree.Path}", options.Quiet);
            }
        }

        OutputWriter.WriteMessage("Dry run: nothing was removed. Run arb prune --apply to remove the ticked trees.", options.Quiet);
    }

    private static void WriteOutput(
        CliOptions options,
        bool apply,
        bool interactive,
        List<PruneCandidate> candidates,
        List<string> removed,
        List<PruneSkipped> skipped,
        List<string> partial,
        List<string> warnings)
    {
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new PruneResult
                {
                    DryRun = !apply,
                    Removed = removed,
                    Skipped = skipped,
                    Candidates = candidates,
                    Partial = partial,
                    Warnings = warnings,
                },
                PruneJsonContext.Default.PruneResult);
            return;
        }

        if (interactive)
        {
            foreach (string path in removed)
            {
                OutputWriter.WriteMessage($"Removed: {path}", options.Quiet);
            }

            if (removed.Count == 0 && skipped.Count == 0)
            {
                OutputWriter.WriteMessage("No trees were removed.", options.Quiet);
            }
        }
        else
        {
            foreach (PruneCandidate candidate in candidates)
            {
                OutputWriter.WriteMessage($"{(apply ? "Removed" : "Candidate")}: {candidate.Grove}/{candidate.Repo} ({candidate.Reason}, safe={candidate.Safe}) {candidate.Path}", options.Quiet);
            }

            if (candidates.Count == 0)
            {
                OutputWriter.WriteMessage("No prune candidates.", options.Quiet);
            }
        }

        foreach (PruneSkipped skip in skipped)
        {
            OutputWriter.WriteMessage($"Skipped {skip.Grove}/{skip.Repo}: {skip.Why}", options.Quiet);
        }

        foreach (string name in partial)
        {
            string note = interactive
                ? $"{name} keeps its remaining trees."
                : $"{name} was left intact.";
            OutputWriter.WriteMessage($"Partial grove: {note}", options.Quiet);
        }

        foreach (string warning in warnings)
        {
            OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
        }
    }

    private static void RunGroveEvent(
        ForestDocument document,
        ArboristConfig config,
        PruneGroveModel grove,
        string eventName,
        List<string> warnings)
    {
        GroveEntry? entry = document.Groves.FirstOrDefault(g => string.Equals(g.Name, grove.Name, StringComparison.Ordinal));
        Extensions.ExtensionRunner.RunEvent(
            eventName,
            new Extensions.ExtensionContext { Document = document, Config = config, Grove = entry },
            warnings);
    }

    private static PruneCandidate ToCandidate(PruneTreeModel tree)
        => new()
        {
            Grove = tree.Grove,
            Repo = tree.Repo,
            Path = tree.Path,
            Branch = tree.Branch,
            Reason = tree.Reason,
            Safe = tree.Safe,
        };

    private static string SkipWhy(PruneTreeModel tree) => tree.Reason switch
    {
        "unsafe" => $"{tree.Repo} in {tree.Grove} was merged but has {tree.Ahead} local commit(s); pass --force-local-commits to prune it.",
        _ => $"{tree.Repo} in {tree.Grove} {tree.LockWhy}.",
    };

    /// <summary>How much of a branch is already on the default branch.</summary>
    private enum Landed
    {
        No,

        /// <summary>An earlier state of the branch was merged; commits were added since (AC-P6).</summary>
        Earlier,

        /// <summary>Everything on the branch is on the default branch.</summary>
        Whole,
    }

    /// <summary>
    /// Compares a branch with origin's default branch (the local one is rarely updated when the
    /// work happens in groves). Anything unclear counts as not landed, so the tree stays.
    /// </summary>
    private static Landed ReadLanded(RepoEntry? repo, string branch)
    {
        if (repo?.Path is null || !Directory.Exists(repo.Path)
            || string.IsNullOrWhiteSpace(repo.DefaultBranch)
            || branch.StartsWith("HEAD", StringComparison.Ordinal))
        {
            return Landed.No;
        }

        string target = GitCli.ResolveStartPoint(repo.Path, repo.DefaultBranch);
        if (GitCli.IsAncestor(repo.Path, branch, target))
        {
            // AC-P1: a branch that never carried work is a fresh grove, not a merged one.
            return GitCli.IsZeroCommitBranch(repo.Path, branch, repo.DefaultBranch) ? Landed.No : Landed.Whole;
        }

        // Rebase merge: each commit has an equivalent on the target. git cherry lists the oldest
        // first and leaves out merge commits, whose conflict resolutions may exist only here.
        string[] commits = GitLines(repo.Path, "cherry", target, branch);
        if (commits.Length > 0
            && commits.All(IsOnTarget)
            && GitCli.Run(repo.Path, "rev-list", "--merges", $"{target}..{branch}") is { ExitCode: 0, StdOut: "" })
        {
            return Landed.Whole;
        }

        Landed squashed = ReadSquashed(repo.Path, target, branch);
        if (squashed != Landed.No)
        {
            return squashed;
        }

        // Only the oldest commits count as an earlier merge: one from the middle was cherry-picked.
        return (commits.Length > 0 && IsOnTarget(commits[0])) || HasMergeCommit(repo.Path, target, branch)
            ? Landed.Earlier
            : Landed.No;
    }

    /// <summary>
    /// Squash merge: squashes the branch, as it is now and as it was at each earlier commit, onto
    /// the merge base and asks git cherry which of those the target has. The squashes become the
    /// parents of one throwaway commit, so a single git cherry checks them all. No ref points to
    /// these commits, so git's own cleanup removes them.
    /// </summary>
    private static Landed ReadSquashed(string repoRoot, string target, string branch)
    {
        string[] mergeBase = GitLines(repoRoot, "merge-base", target, branch);
        if (mergeBase.Length != 1)
        {
            return Landed.No;
        }

        string from = mergeBase[0];
        string[] baseTree = GitLines(repoRoot, "rev-parse", from + "^{tree}");
        string[] trees = GitLines(repoRoot, "log", "--no-show-signature", "--first-parent", "-n", "100", "--format=%T", $"{from}..{branch}");
        if (baseTree.Length != 1 || trees.Length == 0)
        {
            return Landed.No;
        }

        // A state without changes would match any empty commit on the target.
        List<string> squashes = [];
        string? whole = null;
        foreach (string tree in trees.Distinct().Where(t => t != baseTree[0]))
        {
            string[] squash = CommitTree(repoRoot, tree, [from]);
            if (squash.Length != 1)
            {
                return Landed.No;
            }

            squashes.Add(squash[0]);
            if (tree == trees[0])
            {
                whole = squash[0];
            }
        }

        if (squashes.Count == 0)
        {
            return Landed.No;
        }

        string[] all = CommitTree(repoRoot, baseTree[0], [from, .. squashes]);
        if (all.Length != 1)
        {
            return Landed.No;
        }

        HashSet<string> found = GitLines(repoRoot, "cherry", target, all[0]).Where(IsOnTarget).Select(line => line[2..]).ToHashSet();
        return found.Count == 0 ? Landed.No
            : whole is not null && found.Contains(whole) ? Landed.Whole
            : Landed.Earlier;
    }

    /// <summary>True when a merge commit the branch does not have merged one of its commits.</summary>
    private static bool HasMergeCommit(string repoRoot, string target, string branch)
    {
        HashSet<string> branchCommits = [.. GitLines(repoRoot, "rev-list", branch, "--")];
        return GitLines(repoRoot, "log", "--merges", "-n", "100", "--format=%P", $"{branch}..{target}")
            .Any(parents => parents.Split(' ').Skip(1).Any(branchCommits.Contains));
    }

    private static bool IsOnTarget(string cherryLine) => cherryLine.StartsWith("- ", StringComparison.Ordinal);

    /// <summary>Creates a commit without touching any ref; it needs no configured git identity.</summary>
    private static string[] CommitTree(string repoRoot, string tree, IEnumerable<string> parents)
        => GitLines(
            repoRoot,
            ["-c", "user.name=arb", "-c", "user.email=arb@localhost", "commit-tree", tree, "-m", "arb prune check", .. parents.SelectMany(p => new[] { "-p", p })]);

    /// <summary>The lines git printed, or none when it failed.</summary>
    private static string[] GitLines(string repoRoot, params string[] arguments)
    {
        GitResult result = GitCli.Run(repoRoot, arguments);
        return result.ExitCode == 0
            ? result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    private static bool IsStale(string treePath, TimeSpan staleAge)
    {
        GitResult result = GitCli.Run(treePath, "log", "-1", "--format=%ct");
        if (result.ExitCode != 0 || !long.TryParse(result.StdOut, out long unix))
        {
            return false;
        }

        return DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(unix) > staleAge;
    }

    private static TimeSpan ParseOlderThan(string? value, int defaultDays)
    {
        if (value is null)
        {
            return TimeSpan.FromDays(defaultDays > 0 ? defaultDays : 30);
        }

        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double days)
            || days <= 0)
        {
            throw CommandLine.UsageError($"Invalid --older-than value '{value}'. Expected a positive number of days.");
        }

        return TimeSpan.FromDays(days);
    }

    private static void SaveUndo(string home, List<UndoEntry> entries)
    {
        string path = Path.Combine(home, "undo.json");
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new UndoDocument { Removed = entries }, PruneJsonContext.Default.UndoDocument));
        File.Move(temp, path, overwrite: true);
    }
}
