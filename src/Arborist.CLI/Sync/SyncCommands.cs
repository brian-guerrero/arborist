using System.Text.Json.Serialization;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Sync;

internal static class SyncCommands
{
    public static int Sync(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        List<GroveEntry> groves = options.Positionals.ElementAtOrDefault(1) is string input
            ? [Navigation.NavigationCommands.ResolveWithPicker(document, config, input, options).Grove]
            : document.Groves;

        List<string> updated = [];
        List<string> diverged = [];
        List<string> warnings = [];

        foreach (GroveEntry grove in groves)
        {
            SyncGroveResult result = SyncGrove(document, config, grove, options.Has("--merge"), options.Has("--rebase"));
            updated.AddRange(result.Updated);
            diverged.AddRange(result.Diverged);
            warnings.AddRange(result.Warnings);
        }

        string message = $"Updated {updated.Count} tree(s); {diverged.Count} diverged.";
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new SyncResult
                {
                    Updated = updated,
                    Diverged = diverged,
                    Warnings = warnings,
                },
                SyncJsonContext.Default.SyncResult);
        }
        else
        {
            OutputWriter.WriteMessage(message, options.Quiet);
            foreach (string warning in warnings)
            {
                OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
            }
        }

        return diverged.Count > 0 ? 5 : 0;
    }

    /// <summary>
    /// Fetches and updates every tree of one grove (AC-D1): fast-forward only by default,
    /// --merge or --rebase opt into the other strategies. Never pushes. Returns the per-path
    /// results so callers that cannot print (the interactive dashboard) can show them inline.
    /// </summary>
    public static SyncGroveResult SyncGrove(
        ForestDocument document,
        ArboristConfig config,
        GroveEntry grove,
        bool merge,
        bool rebase)
    {
        List<string> updated = [];
        List<string> diverged = [];
        List<string> warnings = [];

        foreach (string repoName in grove.Repos)
        {
            string treePath = ForestPaths.TreePath(document, config, grove, repoName);
            RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));
            if (!Directory.Exists(treePath))
            {
                warnings.Add($"Tree {grove.Name}/{repoName} is missing at {treePath}.");
                continue;
            }

            GitResult fetch = GitCli.Fetch(treePath);
            if (fetch.ExitCode != 0)
            {
                warnings.Add($"Could not fetch {treePath}: {GitCli.ErrorLine(fetch.StdErr)}");
                continue;
            }

            string target;
            try
            {
                target = StartPoint(repo);
            }
            catch (ArbException error)
            {
                warnings.Add($"Could not update {treePath}: {error.Message}");
                continue;
            }

            if (rebase)
            {
                GitResult rebaseResult = GitCli.RunToEnd(treePath, "rebase", target);
                if (rebaseResult.ExitCode == 0)
                {
                    updated.Add(treePath);
                }
                else
                {
                    diverged.Add(treePath);
                    warnings.Add($"Conflict while rebasing {treePath}: {GitCli.ErrorLine(rebaseResult.StdErr)}");
                }

                continue;
            }

            GitResult ff = merge
                ? GitCli.RunToEnd(treePath, "merge", "--no-edit", target)
                : GitCli.RunToEnd(treePath, "merge", "--ff-only", target);
            if (ff.ExitCode == 0)
            {
                updated.Add(treePath);
            }
            else
            {
                diverged.Add(treePath);
                warnings.Add($"{treePath} has diverged from its upstream; run arb rebase {grove.Name}.");
            }
        }

        // AC-X3: grove.synced runs after arb sync finishes for a grove.
        Extensions.ExtensionRunner.RunEvent(
            Extensions.ExtensionEvents.GroveSynced,
            new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
            warnings);

        return new SyncGroveResult([.. updated], [.. diverged], [.. warnings]);
    }

    public static int Rebase(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        List<GroveEntry> groves = options.Positionals.ElementAtOrDefault(1) is string input
            ? [Navigation.NavigationCommands.ResolveWithPicker(document, config, input, options).Grove]
            : document.Groves;

        List<string> rebased = [];
        List<string> warnings = [];

        if (options.Has("--abort"))
        {
            foreach (GroveEntry grove in groves)
            {
                RebaseRecord record = OpenRecord(grove);
                bool failed = false;
                foreach (string repoName in grove.Repos)
                {
                    string treePath = ForestPaths.TreePath(document, config, grove, repoName);
                    bool aborted = false;
                    if (RebaseInProgress(treePath))
                    {
                        if (record.Exists && !record.IsUntouched(repoName, treePath))
                        {
                            warnings.Add(record.LeftAlone(repoName, treePath, "the rebase in progress there is not the one arb started"));
                            continue;
                        }

                        GitResult abort = GitCli.RunToEnd(treePath, "rebase", "--abort");
                        if (abort.ExitCode != 0)
                        {
                            warnings.Add($"Could not abort rebase in {treePath}: {GitCli.ErrorLine(abort.StdErr)}");
                            failed = true;
                            continue;
                        }

                        aborted = true;
                    }

                    // AC-D2: trees that rebased before the conflict go back too.
                    bool restored = record.Restore(repoName, treePath, out string? warning, out bool restoreFailed);
                    failed |= restoreFailed;
                    if (warning is not null)
                    {
                        warnings.Add(warning);
                    }

                    if (aborted || restored)
                    {
                        rebased.Add(treePath);
                    }
                }

                // Kept after a git failure, so --abort can be tried again.
                if (record.Exists && !failed)
                {
                    record.Clear();
                }
            }

            WriteResult(options, $"Aborted rebase in {rebased.Count} tree(s).", rebased, warnings);
            return warnings.Count > 0 ? 5 : 0;
        }

        bool continuing = options.Has("--continue");
        if (continuing)
        {
            // Resume only the groves a run stopped in; the others were never part of it.
            groves = groves
                .Where(g => OpenRecord(g).Exists || g.Repos.Any(r => RebaseInProgress(ForestPaths.TreePath(document, config, g, r))))
                .ToList();
        }

        if (continuing && groves.Count == 0)
        {
            throw new ArbException(
                "sync-conflict",
                "No rebase is in progress.",
                "Run arb rebase <grove> to start one.",
                5);
        }

        // Every tree's position is recorded before the first one moves. A run that starts while a
        // record exists resumes it: the original positions stay.
        List<(GroveEntry Grove, RebaseRecord Record, bool Resumed)> runs = [];
        foreach (GroveEntry grove in groves)
        {
            RebaseRecord record = OpenRecord(grove);
            runs.Add((grove, record, record.Exists));
        }

        foreach ((GroveEntry grove, RebaseRecord record, _) in runs)
        {
            record.AddMissing(grove.Repos.Select(r => (r, ForestPaths.TreePath(document, config, grove, r))));
        }

        foreach ((GroveEntry grove, RebaseRecord record, bool resumed) in runs)
        {
            // Without a record, --continue starts at the tree whose rebase is in progress.
            bool skipping = continuing && !resumed;
            foreach (string repoName in grove.Repos)
            {
                string treePath = ForestPaths.TreePath(document, config, grove, repoName);
                if (!Directory.Exists(treePath))
                {
                    warnings.Add($"Tree {grove.Name}/{repoName} is missing at {treePath}.");
                    continue;
                }

                bool inProgress = RebaseInProgress(treePath);
                if (!inProgress && (skipping || (continuing && record.IsRebased(repoName))))
                {
                    continue;
                }

                bool untouched = record.IsUntouched(repoName, treePath);
                if (!inProgress)
                {
                    RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));
                    GitResult rebase = GitCli.RunToEnd(treePath, "rebase", StartPoint(repo));
                    if (rebase.ExitCode != 0)
                    {
                        List<string> conflicts = ConflictedFiles(treePath);
                        warnings.Add($"Rebase stopped at {treePath} on branch '{repoName}'.");
                        foreach (string file in conflicts)
                        {
                            warnings.Add($"  conflict: {file}");
                        }

                        if (conflicts.Count == 0)
                        {
                            warnings.Add($"  {GitCli.ErrorLine(rebase.StdErr)}");
                        }

                        warnings.Add("Resolve the conflicts, then run arb rebase --continue or arb rebase --abort.");
                        if (!RebaseInProgress(treePath) && runs.All(r => !r.Resumed && r.Record.NothingMoved))
                        {
                            // Git refused to start and no tree has moved: there is nothing to abort.
                            ClearRecords();
                        }

                        WriteResult(options, $"Rebase stopped at {treePath}.", rebased, warnings);
                        return 5;
                    }

                    rebased.Add(treePath);
                }
                else
                {
                    GitResult next = GitCli.RunToEnd(treePath, "rebase", "--continue");
                    skipping = false;
                    if (next.ExitCode != 0)
                    {
                        List<string> conflicts = ConflictedFiles(treePath);
                        warnings.Add($"Rebase still has conflicts in {treePath}.");
                        foreach (string file in conflicts)
                        {
                            warnings.Add($"  conflict: {file}");
                        }

                        warnings.Add("Resolve them and run arb rebase --continue again, or arb rebase --abort.");
                        WriteResult(options, $"Rebase stopped at {treePath}.", rebased, warnings);
                        return 5;
                    }

                    rebased.Add(treePath);
                }

                // Work added since arb last left the tree is not arb's to discard, so such a tree
                // is not marked and --abort leaves it alone.
                if (untouched)
                {
                    record.SetRebased(repoName, treePath);
                }
            }
        }

        ClearRecords();
        WriteResult(options, $"Rebased {rebased.Count} tree(s).", rebased, warnings);
        return warnings.Count > 0 ? 5 : 0;

        RebaseRecord OpenRecord(GroveEntry grove)
            => RebaseRecord.Open(ForestPaths.GrovePath(document, config, grove));

        void ClearRecords()
        {
            foreach ((_, RebaseRecord record, _) in runs)
            {
                if (record.Exists)
                {
                    record.Clear();
                }
            }
        }
    }

    private static string StartPoint(RepoEntry? repo)
    {
        if (repo is null || string.IsNullOrWhiteSpace(repo.DefaultBranch))
        {
            return "main";
        }

        return repo.Path is not null && Directory.Exists(repo.Path)
            ? GitCli.ResolveStartPoint(repo.Path, repo.DefaultBranch)
            : repo.DefaultBranch;
    }

    private static bool RebaseInProgress(string treePath)
    {
        if (!Directory.Exists(treePath))
        {
            return false;
        }

        GitResult gitDir = GitCli.Run(treePath, "rev-parse", "--git-path", "rebase-merge");
        if (gitDir.ExitCode == 0)
        {
            string path = gitDir.StdOut;
            if (!Path.IsPathRooted(path))
            {
                path = Path.Combine(treePath, path);
            }

            if (Directory.Exists(path))
            {
                return true;
            }
        }

        GitResult applyDir = GitCli.Run(treePath, "rev-parse", "--git-path", "rebase-apply");
        if (applyDir.ExitCode == 0)
        {
            string path = applyDir.StdOut;
            if (!Path.IsPathRooted(path))
            {
                path = Path.Combine(treePath, path);
            }

            return Directory.Exists(path);
        }

        return false;
    }

    private static List<string> ConflictedFiles(string treePath)
    {
        GitResult result = GitCli.RunToEnd(treePath, "diff", "--name-only", "--diff-filter=U");
        return result.ExitCode == 0
            ? result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];
    }

    private static void WriteResult(CliOptions options, string message, List<string> updated, List<string> warnings)
    {
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new SyncResult { Updated = updated, Diverged = [], Warnings = warnings },
                SyncJsonContext.Default.SyncResult);
        }
        else
        {
            OutputWriter.WriteMessage(message, options.Quiet);
            foreach (string warning in warnings)
            {
                OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
            }
        }
    }
}

internal sealed class SyncResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("updated")]
    public List<string> Updated { get; init; } = [];

    [JsonPropertyName("diverged")]
    public List<string> Diverged { get; init; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

/// <summary>Per-grove sync outcome (AC-D1) for callers that show results inline.</summary>
internal sealed record SyncGroveResult(List<string> Updated, List<string> Diverged, List<string> Warnings);

[JsonSerializable(typeof(SyncResult))]
internal partial class SyncJsonContext : JsonSerializerContext;
