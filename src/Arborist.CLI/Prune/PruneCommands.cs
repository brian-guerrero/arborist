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
        bool apply = options.Has("--apply");
        bool keepBranch = options.Has("--keep-branch");
        bool forceLocalCommits = options.Has("--force-local-commits");
        bool offline = options.Has("--offline");
        TimeSpan staleAge = ParseOlderThan(options.Value("--older-than"), config.Groves.StaleDays);

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        List<PruneCandidate> candidates = [];
        List<PruneSkipped> skipped = [];
        List<string> removed = [];
        List<string> partial = [];
        List<string> warnings = [];
        List<UndoEntry> undoEntries = [];
        Dictionary<string, string> headCommits = [];
        List<(GroveEntry Grove, List<(PruneCandidate Candidate, string? SkipReason)> Decisions)> evaluated = [];

        foreach (GroveEntry grove in document.Groves)
        {
            List<(PruneCandidate Candidate, string? SkipReason)> decisions = [];
            foreach (string repoName in grove.Repos)
            {
                string treePath = ForestPaths.TreePath(document, config, grove, repoName);
                RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));
                decisions.Add(Evaluate(document, config, grove, repoName, repo, treePath, staleAge, offline, forceLocalCommits));
            }

            evaluated.Add((grove, decisions));
            foreach (var (candidate, skipReason) in decisions)
            {
                if (candidate.Reason.Length == 0)
                {
                    continue;
                }

                candidates.Add(candidate);
                if (skipReason is not null)
                {
                    skipped.Add(new PruneSkipped
                    {
                        Grove = grove.Name,
                        Repo = candidate.Repo,
                        Path = candidate.Path,
                        Why = skipReason,
                    });
                }
            }
        }

        // AC-Q8: interactive prune review with a typed confirmation; no removal is a single click.
        HashSet<string>? approved = null;
        if (apply && candidates.Count > 0 && !options.Has("--yes") && Ui.ArbUi.CanPrompt(options))
        {
            approved = Ui.ArbUi.ReviewPrune(candidates, options, config);
            if (approved is null)
            {
                OutputWriter.WriteMessage("Prune cancelled.", options.Quiet);
                return 0;
            }
        }

        if (apply)
        {
            foreach ((GroveEntry grove, List<(PruneCandidate Candidate, string? SkipReason)> decisions) in evaluated)
            {
                foreach (var (candidate, _) in decisions)
                {
                    if (candidate.Reason.Length > 0 && !headCommits.ContainsKey(candidate.Path))
                    {
                        headCommits[candidate.Path] = GitCli.Run(candidate.Path, "rev-parse", "HEAD").StdOut;
                    }
                }

                bool removable = decisions.All(d => d.Candidate.Reason.Length > 0
                    && d.SkipReason is null
                    && (approved is null || approved.Contains(d.Candidate.Path)));
                if (!removable)
                {
                    if (decisions.Any(d => d.Candidate.Reason.Length > 0
                            && (approved is null || approved.Contains(d.Candidate.Path))))
                    {
                        partial.Add(grove.Name);
                    }

                    continue;
                }

                // AC-X3/X4: a grove.pruning hook can block the removal of this grove.
                Extensions.ExtensionRunner.RunEvent(
                    Extensions.ExtensionEvents.GrovePruning,
                    new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
                    warnings);

                foreach (var (candidate, _) in decisions)
                {
                    RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, candidate.Repo, StringComparison.OrdinalIgnoreCase));
                    string repoRoot = repo?.Path ?? candidate.Path;
                    if (candidate.Reason != "missing" && Directory.Exists(candidate.Path))
                    {
                        GitResult remove = GitCli.WorktreeRemove(repoRoot, candidate.Path);
                        if (remove.ExitCode != 0)
                        {
                            warnings.Add($"Could not remove {candidate.Path}: {FirstLine(remove.StdErr)}");
                            continue;
                        }
                    }

                    if (!keepBranch && repoRoot != candidate.Path)
                    {
                        GitResult branch = GitCli.Run(repoRoot, "branch", "-d", candidate.Branch);
                        if (branch.ExitCode != 0)
                        {
                            warnings.Add($"Worktree {candidate.Path} was removed, but branch {candidate.Branch} was kept: {FirstLine(branch.StdErr)}");
                        }
                    }

                    removed.Add(candidate.Path);
                    undoEntries.Add(new UndoEntry
                    {
                        Grove = grove.Name,
                        Repo = candidate.Repo,
                        Path = candidate.Path,
                        Branch = candidate.Branch,
                        RepoRoot = repo?.Path,
                        Commit = headCommits.GetValueOrDefault(candidate.Path),
                    });
                }

                if (removed.Count > 0)
                {
                    string grovePath = ForestPaths.GrovePath(document, config, grove);
                    if (Directory.Exists(grovePath) && !Directory.EnumerateFileSystemEntries(grovePath).Any())
                    {
                        Directory.Delete(grovePath);
                    }

                    // AC-X3: grove.pruned runs after a grove is removed.
                    Extensions.ExtensionRunner.RunEvent(
                        Extensions.ExtensionEvents.GrovePruned,
                        new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
                        warnings);
                }
            }
        }

        if (apply && removed.Count > 0)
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
        }
        else
        {
            foreach (PruneCandidate candidate in candidates)
            {
                OutputWriter.WriteMessage($"{(apply ? "Removed" : "Candidate")}: {candidate.Grove}/{candidate.Repo} ({candidate.Reason}, safe={candidate.Safe}) {candidate.Path}", options.Quiet);
            }

            foreach (PruneSkipped skip in skipped)
            {
                OutputWriter.WriteMessage($"Skipped {skip.Grove}/{skip.Repo}: {skip.Why}", options.Quiet);
            }

            foreach (string name in partial)
            {
                OutputWriter.WriteMessage($"Partial grove: {name} was left intact.", options.Quiet);
            }

            foreach (string warning in warnings)
            {
                OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
            }

            if (candidates.Count == 0)
            {
                OutputWriter.WriteMessage("No prune candidates.", options.Quiet);
            }
        }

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

            GitResult branchCheck = GitCli.Run(repoRoot, "show-ref", "--verify", "--quiet", $"refs/heads/{entry.Branch}");
            GitResult add;
            if (branchCheck.ExitCode == 0)
            {
                add = GitCli.Run(15000, repoRoot, "worktree", "add", entry.Path, entry.Branch);
            }
            else if (!string.IsNullOrWhiteSpace(entry.Commit))
            {
                add = GitCli.Run(15000, repoRoot, "worktree", "add", "-b", entry.Branch, entry.Path, entry.Commit);
            }
            else
            {
                warnings.Add($"Skipped {entry.Path}: branch '{entry.Branch}' no longer exists.");
                continue;
            }

            if (add.ExitCode != 0)
            {
                warnings.Add($"Could not restore {entry.Path}: {FirstLine(add.StdErr)}");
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

    private static (PruneCandidate Candidate, string? SkipReason) Evaluate(
        ForestDocument document,
        ArboristConfig config,
        GroveEntry grove,
        string repoName,
        RepoEntry? repo,
        string treePath,
        TimeSpan staleAge,
        bool offline,
        bool forceLocalCommits)
    {
        TreeInfo? info = GitCli.ReadTreeInfo(treePath, repo?.DefaultBranch);
        PruneCandidate candidate = new()
        {
            Grove = grove.Name,
            Repo = repoName,
            Path = treePath,
            Branch = info?.Branch ?? string.Empty,
            Reason = string.Empty,
            Safe = false,
        };

        if (info is null)
        {
            return (candidate with { Reason = "missing", Safe = true }, null);
        }

        string? whyUnsafe = UnsafeReason(info);
        PrInfo? pr = offline ? null : Status.StatusCommands.TryReadPr(repo, info.Branch);
        bool mergedSignal = pr?.State == "merged"
            || IsMergedIntoDefault(repo, info.Branch)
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
        else if (IsMergedIntoDefault(repo, info.Branch))
        {
            reason = "merged";
        }
        else if (IsStale(treePath, staleAge))
        {
            reason = "stale";
        }

        if (reason.Length == 0)
        {
            return (candidate, null);
        }

        candidate = candidate with { Reason = reason, Safe = whyUnsafe is null && reason != "unsafe" };
        if (reason == "unsafe")
        {
            return (candidate, $"{repoName} in {grove.Name} was merged but has {info.Ahead} local commit(s); pass --force-local-commits to prune it.");
        }

        if (whyUnsafe is not null)
        {
            return (candidate, whyUnsafe);
        }

        return (candidate, null);
    }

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

    private static string? UnsafeReason(TreeInfo info)
    {
        if (info.DirtyFiles > 0)
        {
            return $"has {info.DirtyFiles} uncommitted file(s)";
        }

        if (info.Ahead > 0)
        {
            return $"has {info.Ahead} unpushed commit(s)";
        }

        return null;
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

    private static string FirstLine(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "git exited with an error";
}
