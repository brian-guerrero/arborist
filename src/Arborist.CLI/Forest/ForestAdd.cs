using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Forest;

internal static class ForestAdd
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static int Execute(CliOptions options, ArboristConfig config)
    {
        string input = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <path|url> for arb forest add.");
        input = StateStore.ExpandHome(input);
        bool isUrl = GitCli.IsGitUrl(input);

        string? explicitName = options.Value("--name");
        if (explicitName is not null)
        {
            ValidateName(explicitName);
        }

        string? explicitProvider = options.Value("--provider")?.ToLowerInvariant();
        if (explicitProvider is not null && explicitProvider is not ("github" or "gitlab" or "azure" or "none"))
        {
            throw CommandLine.UsageError($"Unknown provider '{explicitProvider}'. Expected github, gitlab, azure, or none.");
        }

        string name;
        string? path;
        string? remote;
        string defaultBranch;

        if (isUrl)
        {
            name = explicitName ?? GitCli.NameFromUrl(input);
            path = null;
            remote = input;
            defaultBranch = GitCli.DetectRemoteDefaultBranch(input);
        }
        else
        {
            path = GitCli.ResolveLocalRepoRoot(input);
            name = explicitName ?? Path.GetFileName(path);
            remote = GitCli.GetRemoteUrl(path);
            defaultBranch = GitCli.DetectLocalDefaultBranch(path);
        }

        string provider = explicitProvider ?? GitCli.DetectProvider(remote);

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        RepoEntry? duplicate = FindDuplicate(document.Repos, name, path, remote);
        if (duplicate is not null)
        {
            ReportExisting(duplicate, options);
            return 0;
        }

        RepoEntry? sameName = document.Repos.FirstOrDefault(r =>
            string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
        if (sameName is not null)
        {
            throw new ArbException(
                "repo-exists",
                $"A different repository named '{name}' is already registered at '{sameName.Path ?? sameName.Remote}'.",
                $"Run arb forest add <path|url> --name <other-name> to choose a unique name.",
                3);
        }

        RepoEntry entry = new()
        {
            Name = name,
            Path = path,
            Remote = remote,
            Provider = provider,
            DefaultBranch = defaultBranch,
        };

        List<string> warnings = [];
        if (options.DryRun)
        {
            warnings.Add("dry-run: forest.json was not modified.");
        }
        else
        {
            document.Repos.Add(entry);
            store.Save(document);

            // AC-X3: forest.repo-added runs after a repository is registered.
            Extensions.ExtensionRunner.RunEvent(
                Extensions.ExtensionEvents.ForestRepoAdded,
                new Extensions.ExtensionContext { Document = document, Config = config, Repo = entry },
                warnings);
        }

        if (options.Json)
        {
            OutputWriter.WriteJson(
                new AddResult
                {
                    Added = !options.DryRun,
                    Repo = entry,
                    Warnings = warnings,
                },
                ArboristJsonContext.Default.AddResult);
        }
        else
        {
            string location = path ?? remote ?? name;
            string verb = options.DryRun ? "Would register" : "Registered";
            OutputWriter.WriteMessage(
                $"{verb} {name} (default branch: {defaultBranch}, provider: {provider}) at {location}.",
                options.Quiet || options.Json);
            foreach (string warning in warnings)
            {
                OutputWriter.WriteMessage($"arb: {warning}", options.Quiet || options.Json);
            }
        }

        return 0;
    }

    private static void ValidateName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value is "." or ".."
            || value != value.Trim()
            || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || value.Contains('/')
            || value.Contains('\\'))
        {
            throw CommandLine.UsageError($"Invalid repository name '{value}'.");
        }
    }

    private static RepoEntry? FindDuplicate(List<RepoEntry> repos, string name, string? path, string? remote)
    {
        foreach (RepoEntry repo in repos)
        {
            if (path is not null && repo.Path is not null
                && string.Equals(repo.Path, path, PathComparison))
            {
                return repo;
            }

            if (remote is not null && repo.Remote is not null
                && string.Equals(repo.Remote, remote, StringComparison.OrdinalIgnoreCase))
            {
                return repo;
            }

            if (string.Equals(repo.Name, name, StringComparison.OrdinalIgnoreCase)
                && path is null
                && repo.Path is null)
            {
                return repo;
            }
        }

        return null;
    }

    private static void ReportExisting(RepoEntry existing, CliOptions options)
    {
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new AddResult
                {
                    Added = false,
                    Repo = existing,
                    Warnings = [],
                },
                ArboristJsonContext.Default.AddResult);
        }
        else
        {
            OutputWriter.WriteMessage(
                $"{existing.Name} is already registered ({existing.Path ?? existing.Remote}); no changes made.",
                options.Quiet || options.Json);
        }
    }
}
