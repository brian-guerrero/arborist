using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Forest;

internal static class ForestCommands
{
    public static int List(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        string root = ForestPaths.ForestRoot(document, config);

        if (options.Json)
        {
            OutputWriter.WriteJson(
                new ForestListResult { Root = root, Repos = document.Repos },
                ArboristJsonContext.Default.ForestListResult);
        }
        else
        {
            OutputWriter.WriteMessage($"Forest root: {root}", options.Quiet);
            foreach (RepoEntry repo in document.Repos)
            {
                OutputWriter.WriteMessage(
                    $"{repo.Name}\t{repo.Path ?? repo.Remote}\t{repo.Provider}\t{repo.DefaultBranch}",
                    options.Quiet);
            }
        }

        return 0;
    }

    public static int Remove(CliOptions options, ArboristConfig config)
    {
        string input = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <repo> for arb forest remove.");

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        RepoEntry repo = ResolveRepo(document.Repos, input);

        document.Repos.Remove(repo);
        store.Save(document);

        string message = $"Unregistered {repo.Name}. Files on disk were left untouched.";
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new SimpleResult { Message = message },
                ArboristJsonContext.Default.SimpleResult);
        }
        else
        {
            OutputWriter.WriteMessage(message, options.Quiet);
        }

        return 0;
    }

    public static int Rebuild(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        string root = ForestPaths.ForestRoot(document, config);
        List<string> warnings = [];

        if (!Directory.Exists(root))
        {
            throw new ArbException(
                "grove-not-found",
                $"Forest root '{root}' does not exist.",
                "Create the folder or set [forest].root in config.toml, then run arb forest rebuild again.",
                7);
        }

        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<GroveEntry> groves = [];

        foreach (string dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.', StringComparison.Ordinal))
            {
                continue;
            }

            List<string> repos = [];
            foreach (string sub in Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.Ordinal))
            {
                string subName = Path.GetFileName(sub);
                if (subName.StartsWith('.', StringComparison.Ordinal))
                {
                    continue;
                }

                if (!IsWorktree(sub))
                {
                    continue;
                }

                RepoEntry? repo = document.Repos.FirstOrDefault(r =>
                    string.Equals(r.Name, subName, StringComparison.OrdinalIgnoreCase));
                if (repo is not null)
                {
                    repos.Add(repo.Name);
                }
                else
                {
                    warnings.Add($"{name}/{subName} is a worktree for an unregistered repository; run arb forest add <path>.");
                }
            }

            if (repos.Count == 0)
            {
                continue;
            }

            GroveEntry? existing = document.Groves.FirstOrDefault(g =>
                string.Equals(ForestPaths.FolderName(g, config.Groves.FolderSlug), name, StringComparison.OrdinalIgnoreCase));
            groves.Add(existing ?? new GroveEntry
            {
                Name = name,
                Created = Directory.GetCreationTimeUtc(dir).ToString("O"),
                Repos = repos,
            });
            seen.Add(name);
        }

        foreach (GroveEntry old in document.Groves)
        {
            if (!seen.Contains(ForestPaths.FolderName(old, config.Groves.FolderSlug)))
            {
                warnings.Add($"Dropped grove '{old.Name}' because its folder no longer exists.");
            }
        }

        document.Groves = groves;
        store.Save(document);

        string message = $"Rebuilt forest state from {root}: {groves.Count} grove(s), {document.Repos.Count} repo(s).";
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

    public static RepoEntry ResolveRepo(List<RepoEntry> repos, string input)
    {
        List<RepoEntry> exact = repos
            .Where(r => string.Equals(r.Name, input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        List<RepoEntry> prefixes = repos
            .Where(r => r.Name.StartsWith(input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (prefixes.Count == 1)
        {
            return prefixes[0];
        }

        if (prefixes.Count > 1)
        {
            throw new ArbException(
                "ambiguous-match",
                $"Ambiguous repository '{input}': {string.Join(", ", prefixes.Select(r => r.Name))}.",
                "Use a more specific repository name.",
                2);
        }

        throw new ArbException(
            "repo-missing",
            $"Repository '{input}' is not registered.",
            "Run arb forest list to see registered repositories, or arb forest add <path|url>.",
            7);
    }

    private static bool IsWorktree(string path)
    {
        string gitMarker = Path.Combine(path, ".git");
        return File.Exists(gitMarker) && GitCli.Run(path, "rev-parse", "--is-inside-work-tree").StdOut == "true";
    }
}
