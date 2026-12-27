using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.CLI.Output;
using Arborist.CLI.Shell;
using Arborist.CLI.State;

namespace Arborist.CLI.Forest;

internal static class InitCommand
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "node_modules", "bin", "obj", "target", "vendor", ".cache",
    };

    public static int Execute(CliOptions options, ArboristConfig config)
    {
        string? target = options.Positionals.ElementAtOrDefault(1);
        if (target is "bash" or "zsh" or "fish" or "pwsh" or "powershell")
        {
            Console.Out.WriteLine(ShellScripts.Get(target));
            return 0;
        }

        if (options.Value("--root") is string rootOption)
        {
            ConfigStore.SetForestRoot(rootOption);
            config = ConfigStore.Load();
        }

        string scanDir = Path.GetFullPath(StateStore.ExpandHome(target ?? Directory.GetCurrentDirectory()));
        if (!Directory.Exists(scanDir))
        {
            throw new ArbException(
                "repo-missing",
                $"Directory '{scanDir}' does not exist.",
                "Pass an existing directory to arb init, or omit it to scan the current directory.",
                7);
        }

        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        string forestRoot = ForestPaths.ForestRoot(document, config);

        List<RepoEntry> found = Scan(scanDir, forestRoot);
        List<string> warnings = [];

        if (found.Count == 0)
        {
            string message = $"No git repositories found under {scanDir}.";
            if (options.Json)
            {
                OutputWriter.WriteJson(
                    new InitResult { Directory = scanDir, Found = [], Registered = [], Warnings = warnings },
                    ArboristJsonContext.Default.InitResult);
            }
            else
            {
                OutputWriter.WriteMessage(message, options.Quiet);
            }

            return 0;
        }

        List<RepoEntry> confirmed = [];
        if (options.Has("--yes"))
        {
            confirmed = found;
        }
        else if (Console.IsInputRedirected)
        {
            foreach (RepoEntry repo in found)
            {
                OutputWriter.WriteMessage(
                    $"Found {repo.Name}: {repo.Path} (branch: {repo.DefaultBranch}, provider: {repo.Provider})",
                    options.Quiet);
            }

            throw CommandLine.UsageError("Interactive confirmation requires a TTY; pass --yes to register all found repositories.");
        }
        else
        {
            foreach (RepoEntry repo in found)
            {
                Console.Error.Write($"Register {repo.Name} ({repo.Path})? [Y/n] ");
                string? answer = Console.In.ReadLine();
                if (string.IsNullOrWhiteSpace(answer)
                    || answer.StartsWith('y', StringComparison.OrdinalIgnoreCase))
                {
                    confirmed.Add(repo);
                }
            }
        }

        List<RepoEntry> registered = [];
        if (confirmed.Count > 0)
        {
            using StateStore writeStore = StateStore.OpenForWrite();
            ForestDocument writable = writeStore.Load();
            foreach (RepoEntry candidate in confirmed)
            {
                bool duplicate = writable.Repos.Any(r =>
                    (candidate.Path is not null && string.Equals(r.Path, candidate.Path, StringComparison.Ordinal))
                    || string.Equals(r.Name, candidate.Name, StringComparison.OrdinalIgnoreCase));
                if (duplicate)
                {
                    warnings.Add($"{candidate.Name} is already registered.");
                    continue;
                }

                writable.Repos.Add(candidate);
                registered.Add(candidate);
            }

            if (registered.Count > 0)
            {
                writeStore.Save(writable);
            }
        }

        if (options.Json)
        {
            OutputWriter.WriteJson(
                new InitResult
                {
                    Directory = scanDir,
                    Found = found,
                    Registered = registered,
                    Warnings = warnings,
                },
                ArboristJsonContext.Default.InitResult);
        }
        else
        {
            OutputWriter.WriteMessage($"Found {found.Count} repositories under {scanDir}; registered {registered.Count}.", options.Quiet);
            foreach (string warning in warnings)
            {
                OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
            }
        }

        return 0;
    }

    private static List<RepoEntry> Scan(string scanDir, string forestRoot)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        IEqualityComparer<string> comparer = comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        HashSet<string> visited = new(comparer);
        HashSet<string> registeredRoots = new(comparer);
        List<RepoEntry> found = [];

        void Visit(string dir, int depth)
        {
            if (depth > 2 || visited.Count > 100)
            {
                return;
            }

            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (!visited.Add(full))
            {
                return;
            }

            if (!string.Equals(full, forestRoot, comparison)
                && ForestPaths.IsUnder(full, forestRoot, comparison))
            {
                return;
            }

            GitResult check = GitCli.Run(full, "rev-parse", "--show-toplevel");
            if (check.ExitCode == 0 && check.StdOut.Length > 0)
            {
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(check.StdOut));
                if (string.Equals(root, full, comparison) && registeredRoots.Add(root))
                {
                    string? remote = GitCli.GetRemoteUrl(root);
                    found.Add(new RepoEntry
                    {
                        Name = Path.GetFileName(root),
                        Path = root,
                        Remote = remote,
                        Provider = GitCli.DetectProvider(remote),
                        DefaultBranch = GitCli.DetectLocalDefaultBranch(root),
                    });
                }

                return;
            }

            if (depth == 2)
            {
                return;
            }

            foreach (string sub in Directory.EnumerateDirectories(full))
            {
                string name = Path.GetFileName(sub);
                if (name.StartsWith('.', StringComparison.Ordinal) || IgnoredDirs.Contains(name))
                {
                    continue;
                }

                Visit(sub, depth + 1);
            }
        }

        Visit(scanDir, 0);
        return found.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
