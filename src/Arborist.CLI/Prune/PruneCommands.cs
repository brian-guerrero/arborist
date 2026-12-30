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

    /// <summary>The ref that holds a forced tree's commits and uncommitted files (AC-P9).</summary>
    [JsonPropertyName("saved")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Saved { get; set; }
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
                keepBranch,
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

        WriteOutput(options, apply, interactive, undoEntries.Any(e => e.Saved is not null), candidates, removed, skipped, partial, warnings);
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

        // Forced trees that stay unrestored keep their record, so undo can be run again.
        List<UndoEntry> left = [];

        foreach (UndoEntry entry in undo.Removed)
        {
            if (entry.Saved is not null)
            {
                left.Add(entry);
            }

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
            else if (!string.IsNullOrWhiteSpace(entry.Commit) && entry.Branch.StartsWith("HEAD", StringComparison.Ordinal))
            {
                add = GitCli.RunToEnd(repoRoot, "worktree", "add", "--detach", entry.Path, entry.Commit);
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
            left.Remove(entry);
            if (entry.Saved is not null && ForcedRemoval.Restore(repoRoot, entry) is { } warning)
            {
                warnings.Add(warning);
            }
        }

        // A grove that got no tree back does not come back either.
        document.Groves.RemoveAll(g => g.Repos.Count == 0 && left.Any(e => e.Grove == g.Name));
        store.Save(document);
        if (left.Count > 0)
        {
            SaveUndo(store.Home, left);
        }
        else
        {
            File.Delete(undoPath);
        }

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
        bool mergedSignal = pr?.State == "merged"
            || IsMergedIntoDefaultWithWork(repo, info.Branch)
            || BranchWasMerged(repo, info.Branch);

        string reason = string.Empty;
        if (mergedSignal && info.Ahead > 0 && !forceLocalCommits)
        {
            reason = "unsafe";
        }
        else if (pr?.State is "merged" or "closed")
        {
            reason = pr.State == "merged" ? "merged" : "pr-closed";
        }
        else if (IsMergedIntoDefaultWithWork(repo, info.Branch))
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
            unlockHint = "press f to force it, or commit or stash them";
        }
        else if (info.Ahead > 0 && !(mergedSignal && forceLocalCommits))
        {
            locked = true;
            if (mergedSignal)
            {
                lockWhy = $"merged but has {info.Ahead} local commit(s)";
                unlockHint = "press f to force it, or rerun with --force-local-commits";
            }
            else
            {
                lockWhy = $"has {info.Ahead} unpushed commit(s)";
                unlockHint = "press f to force it, or push them";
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
                    skip = tree.Forced ? ReVerifyForced(tree, keepBranch) : ReVerify(document, tree, forceLocalCommits);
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
                || IsMergedIntoDefaultWithWork(repo, info.Branch)
                || BranchWasMerged(repo, info.Branch);
            if (!(merged && forceLocalCommits))
            {
                return $"{tree.Repo} in {tree.Grove} has {info.Ahead} unpushed commit(s); it changed after the review, so it was not pruned.";
            }
        }

        return null;
    }

    /// <summary>A forced tree may only lose what the user saw and confirmed (AC-P8).</summary>
    private static string? ReVerifyForced(PruneTreeModel tree, bool keepBranch)
        => Directory.Exists(tree.Path)
            && tree.AtRisk is { } confirmed
            && confirmed.SameAs(ForcedRemoval.Read(tree.Path, keepBranch))
                ? null
                : $"{tree.Repo} in {tree.Grove} changed after you confirmed, so it was not pruned.";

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

        string? saved = null;
        if (tree.Forced)
        {
            // AC-P9: without a snapshot, the tree stays.
            try
            {
                saved = repo is null
                    ? throw new ArbException("repo-missing", $"repository '{tree.Repo}' is not registered", string.Empty, 7)
                    : ForcedRemoval.Save(repoRoot, tree.Path);
            }
            catch (ArbException error)
            {
                warnings.Add($"{tree.Path} was not removed, because its work could not be saved first: {error.Message}");
                return false;
            }
        }

        if (tree.Reason != "missing" && Directory.Exists(tree.Path))
        {
            GitResult remove = tree.Forced
                ? GitCli.RunToEnd(repoRoot, "worktree", "remove", "--force", tree.Path)
                : GitCli.WorktreeRemove(repoRoot, tree.Path);
            if (remove.ExitCode != 0)
            {
                // git may have deleted some files already, so the snapshot stays.
                string kept = saved is null ? string.Empty : $". A copy of its work is in {saved}.";
                warnings.Add($"Could not remove {tree.Path}: {GitCli.ErrorLine(remove.StdErr)}{kept}");
                return false;
            }
        }

        if (tree.Forced)
        {
            // git branch -d would refuse; the snapshot keeps the commits.
            if (!keepBranch
                && !tree.Branch.StartsWith("HEAD", StringComparison.Ordinal)
                && GitCli.DeleteBranch(repoRoot, tree.Branch) is { ExitCode: not 0 } failed)
            {
                warnings.Add($"Worktree {tree.Path} was removed, but branch {tree.Branch} was kept: {GitCli.ErrorLine(failed.StdErr)}");
            }
        }
        else if (!keepBranch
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
            Saved = saved,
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
                string reason = tree.Forced
                    ? $"forced, {tree.LockWhy}"
                    : tree.Reason.Length > 0 ? tree.Reason : "selected manually";
                OutputWriter.WriteMessage($"  {tree.Repo} ({reason}) {tree.Path}", options.Quiet);
            }
        }

        OutputWriter.WriteMessage("Dry run: nothing was removed. Run arb prune --apply to remove the ticked trees.", options.Quiet);
    }

    private static void WriteOutput(
        CliOptions options,
        bool apply,
        bool interactive,
        bool undoable,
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

            if (undoable)
            {
                OutputWriter.WriteMessage("arb undo brings back the forced trees with their uncommitted files.", options.Quiet);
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

    private static bool BranchWasMerged(RepoEntry? repo, string branch)
    {
        if (repo?.Path is null || !Directory.Exists(repo.Path)
            || string.IsNullOrWhiteSpace(repo.DefaultBranch)
            || branch.StartsWith("HEAD", StringComparison.Ordinal))
        {
            return false;
        }

        // Squash or rebase merge: equivalent patches exist on the default branch.
        GitResult cherry = GitCli.Run(repo.Path, "cherry", repo.DefaultBranch, branch);
        if (cherry.ExitCode == 0
            && cherry.StdOut.Split('\n').Any(line => line.StartsWith("- ", StringComparison.Ordinal)))
        {
            return true;
        }

        // Merge commit on the default branch whose second parent is on this branch.
        GitResult commits = GitCli.Run(repo.Path, "rev-list", branch);
        if (commits.ExitCode != 0)
        {
            return false;
        }

        HashSet<string> branchCommits = new(
            commits.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.Ordinal);
        GitResult merges = GitCli.Run(repo.Path, "log", "--merges", "-n", "100", "--format=%P", repo.DefaultBranch);
        if (merges.ExitCode != 0)
        {
            return false;
        }

        foreach (string line in merges.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parents = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < parents.Length; i++)
            {
                if (branchCommits.Contains(parents[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsMergedIntoDefault(RepoEntry? repo, string branch)
    {
        if (repo?.Path is null || !Directory.Exists(repo.Path) || string.IsNullOrWhiteSpace(repo.DefaultBranch)
            || branch.StartsWith("HEAD", StringComparison.Ordinal))
        {
            return false;
        }

        GitResult check = GitCli.Run(repo.Path, "merge-base", "--is-ancestor", branch, repo.DefaultBranch);
        return check.ExitCode == 0;
    }

    /// <summary>
    /// AC-P1: the branch is merged into the default branch AND carried work of its own. A
    /// zero-commit branch (still an old tip of the default branch, never advanced) is a fresh
    /// grove, not a merged one, so it is not a candidate; only stale, a provider PR, or a
    /// manual tick in the review can prune it.
    /// </summary>
    private static bool IsMergedIntoDefaultWithWork(RepoEntry? repo, string branch)
        => IsMergedIntoDefault(repo, branch)
            && !(repo is { Path: not null, DefaultBranch.Length: > 0 }
                && GitCli.IsZeroCommitBranch(repo.Path, branch, repo.DefaultBranch));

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
