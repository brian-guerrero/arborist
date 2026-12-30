using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Status;

internal static class StatusCommands
{
    public static int Show(CliOptions options, ArboristConfig config)
    {
        bool watch = options.Has("--watch");
        if (watch && !Ui.ArbUi.IsInteractive)
        {
            throw CommandLine.UsageError("--watch requires a TTY.");
        }

        // The CLI table promises "interactive on a TTY": the dashboard replaces the text
        // rendering when both stdin and stdout are terminals and --json is absent.
        if (!options.Json && Ui.ArbUi.IsInteractive)
        {
            return Ui.StatusDashboard.Show(options, config);
        }

        do
        {
            using StateStore store = StateStore.OpenReadOnly();
            ForestDocument document = store.Load();
            List<GroveEntry> groves = options.Positionals.ElementAtOrDefault(1) is string input
                ? [Navigation.NavigationCommands.ResolveWithPicker(document, config, input, options).Grove]
                : document.Groves;

            StatusResult result = Build(document, config, groves, offline: options.Has("--offline"));
            string? summarize = options.Value("--summarize-cmd");

            if (options.Json)
            {
                OutputWriter.WriteJson(result, ArboristJsonContext.Default.StatusResult);
            }
            else
            {
                string text = FormatHuman(result);
                if (summarize is not null)
                {
                    string summary = Summarize(text, summarize);
                    if (summary.Length > 0)
                    {
                        Console.Out.Write(summary);
                        if (!summary.EndsWith('\n'))
                        {
                            Console.Out.WriteLine();
                        }
                    }
                }
                else
                {
                    Console.Out.Write(text);
                }
            }

            if (!watch)
            {
                break;
            }

            Console.Error.WriteLine("(watching; press Ctrl+C to stop)");
            Thread.Sleep(2000);
            Console.Error.Write("\x1b[H\x1b[J");
        }
        while (true);

        return 0;
    }

    public static int Prompt(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        string? groveName = Navigation.NavigationCommands.CurrentGrove(document, config);
        if (groveName is null)
        {
            return 0;
        }

        GroveEntry grove = document.Groves.First(g => string.Equals(g.Name, groveName, StringComparison.Ordinal));
        int ahead = 0;
        int dirty = 0;
        bool unknown = false;
        foreach (string repoName in grove.Repos)
        {
            RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));
            TreeInfo? info = null;
            try
            {
                info = GitCli.ReadTreeInfo(ForestPaths.TreePath(document, config, grove, repoName), repo?.DefaultBranch);
            }
            catch (ArbException)
            {
                unknown = true;
            }

            if (info is not null)
            {
                ahead += info.Ahead;
                dirty += info.DirtyFiles;
            }
        }

        string segment = grove.Name;
        if (ahead > 0)
        {
            segment += $" ↑{ahead}";
        }

        if (dirty > 0)
        {
            segment += $" ●{dirty}";
        }

        if (unknown)
        {
            segment += " ?";
        }

        Console.Out.WriteLine(segment);
        return 0;
    }

    public static StatusResult Build(ForestDocument document, ArboristConfig config, List<GroveEntry> groves, bool offline)
    {
        string root = ForestPaths.ForestRoot(document, config);
        List<string> warnings = [];

        foreach (RepoEntry repo in document.Repos)
        {
            if (repo.Path is not null && !Directory.Exists(repo.Path))
            {
                warnings.Add($"Registered repository '{repo.Name}' is missing at {repo.Path}. Run arb forest add <new-path> or arb forest remove {repo.Name}.");
            }
        }

        List<(GroveEntry Grove, string Repo)> items = groves
            .SelectMany(g => g.Repos.Select(r => (g, r)))
            .ToList();

        // AC-S3: provider calls start in parallel and never block the local-git render.
        bool ghAvailable = !offline && Open.OpenCommands.CommandExists("gh");
        Dictionary<(string Grove, string Repo), Task<PrInfo?>> prTasks = new();
        if (ghAvailable)
        {
            foreach ((GroveEntry grove, string repoName) in items)
            {
                RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));
                if (repo?.Provider == "github")
                {
                    string branch = ForestPaths.BranchName(config, grove);
                    prTasks[(grove.Name, repoName)] = Task.Run(() => TryReadPr(repo, branch));
                }
            }
        }

        Dictionary<string, TreeStatus> byKey = items
            .AsParallel()
            .WithDegreeOfParallelism(Math.Min(8, Math.Max(1, items.Count)))
            .Select(item =>
            {
                TreeStatus status;
                try
                {
                    status = BuildTree(document, config, item.Grove, item.Repo, warnings, config.Groves.StaleDays);
                }
                catch (ArbException error)
                {
                    status = new TreeStatus
                    {
                        Repo = item.Repo,
                        Path = ForestPaths.TreePath(document, config, item.Grove, item.Repo),
                        Error = error.Message,
                    };
                    lock (warnings)
                    {
                        warnings.Add($"Could not read tree '{item.Repo}' in grove '{item.Grove.Name}': {error.Message}");
                    }
                }

                return (Key: $"{item.Grove.Name}\0{item.Repo}", status);
            })
            .ToDictionary(x => x.Key, x => x.status);

        foreach (KeyValuePair<(string Grove, string Repo), Task<PrInfo?>> pair in prTasks)
        {
            string groveName = pair.Key.Grove;
            string repoName = pair.Key.Repo;
            if (pair.Value.Wait(150))
            {
                if (byKey.TryGetValue($"{groveName}\0{repoName}", out TreeStatus? status))
                {
                    status.Pr = pair.Value.Result;
                }
            }
            else
            {
                warnings.Add($"gh timed out checking PR for {groveName}/{repoName}; status shown without PR state.");
            }
        }

        List<GroveStatus> results = groves.Select(grove =>
        {
            string grovePath = ForestPaths.GrovePath(document, config, grove);
            if (!Directory.Exists(grovePath))
            {
                warnings.Add($"Grove folder for '{grove.Name}' is missing at {grovePath}.");
            }

            List<TreeStatus> trees = grove.Repos
                .Select(r => byKey[$"{grove.Name}\0{r}"])
                .ToList();

            return new GroveStatus
            {
                Name = grove.Name,
                Slug = grove.Slug,
                Path = grovePath,
                State = GroveState(trees),
                Trees = trees,
            };
        }).ToList();

        return new StatusResult
        {
            Forest = root,
            Groves = results,
            Warnings = warnings,
        };
    }

    internal static string GroveState(IReadOnlyCollection<TreeStatus> trees)
        => trees.Count == 0 || trees.All(t => t.State == "missing")
            ? "missing"
            : trees.Any(t => t.State == "missing")
                ? "partial"
                : "active";

    /// <summary>Reads one tree from live git. Safe to call from several threads at once.</summary>
    internal static TreeStatus BuildTree(
        ForestDocument document,
        ArboristConfig config,
        GroveEntry grove,
        string repoName,
        List<string> warnings,
        int staleDays)
    {
        string treePath = ForestPaths.TreePath(document, config, grove, repoName);
        RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));
        TreeInfo? info = GitCli.ReadTreeInfo(treePath, repo?.DefaultBranch);
        if (info is null)
        {
            lock (warnings)
            {
                warnings.Add($"Tree '{repoName}' in grove '{grove.Name}' is missing at {treePath}.");
            }

            return new TreeStatus
            {
                Repo = repoName,
                Path = treePath,
                Branch = string.Empty,
                State = "missing",
                PruneCandidate = new PruneCandidateInfo { Reason = "missing", Safe = true },
            };
        }

        PruneCandidateInfo? candidate = ComputePruneCandidate(repo, treePath, info, TimeSpan.FromDays(staleDays));
        return new TreeStatus
        {
            Repo = repoName,
            Path = treePath,
            Branch = info.Branch,
            Ahead = info.Ahead,
            Behind = info.Behind,
            DirtyFiles = info.DirtyFiles,
            Pr = null,
            PruneCandidate = candidate,
            State = "active",
        };
    }

    private static PruneCandidateInfo? ComputePruneCandidate(
        RepoEntry? repo,
        string treePath,
        TreeInfo info,
        TimeSpan staleAge)
    {
        bool safe = info.DirtyFiles == 0 && info.Ahead == 0;
        string? reason = null;

        if (repo?.Path is not null && Directory.Exists(repo.Path) && !string.IsNullOrWhiteSpace(repo.DefaultBranch))
        {
            string baseBranch = GitCli.ResolveStartPoint(repo.Path, repo.DefaultBranch);
            if (GitCli.IsAncestor(treePath, "HEAD", baseBranch)
                && !GitCli.IsZeroCommitBranch(repo.Path, info.Branch, repo.DefaultBranch))
            {
                reason = "merged";
            }
        }

        if (reason is null && GitCli.LastCommitTime(treePath) is DateTimeOffset last
            && DateTimeOffset.UtcNow - last > staleAge)
        {
            reason = "stale";
        }

        return reason is null ? null : new PruneCandidateInfo { Reason = reason, Safe = safe };
    }

    /// <summary>
    /// The newest pull request whose head is the branch, or null. gh runs inside the registered
    /// clone, which is how it knows the GitHub repository. `pr list --head` matches the branch
    /// name exactly; `pr view 123` would read a numeric branch name as a pull request number.
    /// </summary>
    internal static PrInfo? TryReadPr(RepoEntry? repo, string branch, int timeoutMs = 400)
    {
        if (repo is null || repo.Provider != "github" || !Directory.Exists(repo.Path) || !Open.OpenCommands.CommandExists("gh"))
        {
            return null;
        }

        ProcessStartInfo startInfo = new("gh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = repo.Path,
        };
        foreach (string argument in (string[])["pr", "list", "--head", branch, "--state", "all", "--limit", "1", "--json", "number,state"])
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";

        try
        {
            Process? started = Process.Start(startInfo);
            if (started is null)
            {
                return null;
            }

            using Process process = started;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return null;
            }

            if (process.ExitCode != 0)
            {
                return null;
            }

            using JsonDocument json = JsonDocument.Parse(stdout.Result);
            if (json.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement pr = json.RootElement[0];
            int number = pr.TryGetProperty("number", out JsonElement num) ? num.GetInt32() : 0;
            string state = pr.TryGetProperty("state", out JsonElement st) ? st.GetString() ?? "open" : "open";
            return new PrInfo { Provider = "github", Number = number, State = state.ToLowerInvariant() };
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string FormatHuman(StatusResult result)
    {
        StringBuilder sb = new();
        sb.AppendLine($"forest: {result.Forest}");
        foreach (GroveStatus grove in result.Groves)
        {
            string slug = string.IsNullOrWhiteSpace(grove.Slug) ? string.Empty : $"  \"{grove.Slug}\"";
            sb.AppendLine($"{grove.Name}{slug} [{grove.State}] {grove.Path}");
            foreach (TreeStatus tree in grove.Trees)
            {
                if (tree.State == "missing")
                {
                    sb.AppendLine($"  {tree.Repo,-20} missing  {tree.Path}");
                    continue;
                }

                if (tree.Error is not null)
                {
                    sb.AppendLine($"  {tree.Repo,-20} unknown  {tree.Path}");
                    continue;
                }

                StringBuilder details = new();
                if (tree.Ahead > 0)
                {
                    details.Append($" ↑{tree.Ahead}");
                }

                if (tree.Behind > 0)
                {
                    details.Append($" ↓{tree.Behind}");
                }

                if (tree.DirtyFiles > 0)
                {
                    details.Append($" ●{tree.DirtyFiles}");
                }

                string pr = tree.Pr is null ? string.Empty : $"  PR #{tree.Pr.Number} {tree.Pr.State}";
                string prune = tree.PruneCandidate is null
                    ? string.Empty
                    : $"  [{tree.PruneCandidate.Reason}{(tree.PruneCandidate.Safe ? "" : ", unsafe")}]";
                sb.AppendLine($"  {tree.Repo,-20} {tree.Branch,-20}{details}{pr}{prune}");
            }
        }

        foreach (string warning in result.Warnings)
        {
            sb.AppendLine($"warning: {warning}");
        }

        return sb.ToString();
    }

    private static string Summarize(string text, string command)
    {
        ProcessStartInfo startInfo = new("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);

        try
        {
            using Process process = Process.Start(startInfo)
                ?? throw new ArbException("internal", "Could not start summarize command.", "Check --summarize-cmd.", 1);
            process.StandardInput.Write(text);
            process.StandardInput.Close();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            return output;
        }
        catch (Exception e)
        {
            throw new ArbException("internal", $"Could not run --summarize-cmd: {e.Message}", "Check the command and try again.", 1);
        }
    }
}
