using System.Text.Json;

using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Forest;
using Arborist.CLI.Git;
using Arborist.CLI.Open;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Grove;

internal static class GroveCommands
{
    public static int New(CliOptions options, ArboristConfig config)
    {
        string key = options.Positionals.ElementAtOrDefault(1)
            ?? throw CommandLine.UsageError("Missing <key> for arb new.");
        string? slug = options.Positionals.ElementAtOrDefault(2);

        if (!ForestPaths.IsValidKey(key))
        {
            throw CommandLine.UsageError($"Invalid grove key '{key}'. Use only letters, digits, '.', '_', and '-'.");
        }

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();

        string? repoList = options.Value("--repos");
        string[] repoNames;
        if (repoList is null)
        {
            if (!Ui.ArbUi.CanPrompt(options))
            {
                throw CommandLine.UsageError("Missing --repos <a,b> for arb new.");
            }

            List<string>? picked = Ui.ArbUi.PickRepos(document.Repos, options, config);
            repoNames = picked?.ToArray()
                ?? throw CommandLine.UsageError("Repository selection was cancelled.");
        }
        else
        {
            // "arb new k --repos a, b" arrives as value "a," plus positional "b": without this
            // check the list silently loses "b" (or worse, "b" becomes the grove slug).
            string trimmed = repoList.TrimEnd();
            if (trimmed.EndsWith(',', StringComparison.Ordinal))
            {
                string? next = options.Positionals.ElementAtOrDefault(2);
                throw CommandLine.UsageError(next is null
                    ? "Option '--repos' ended with a comma, so its last repository name is empty."
                    : $"Option '--repos' ended with a comma: the shell split the list, and '{next}' arrived as a separate argument (it would become the grove slug). Pass the list as one argument: --repos {trimmed.TrimEnd(',')},{next}");
            }

            repoNames = repoList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        if (repoNames.Length == 0)
        {
            throw CommandLine.UsageError("--repos must list at least one registered repository.");
        }

        if (options.Positionals.Count > 3)
        {
            throw CommandLine.UsageError(
                $"Unexpected argument '{options.Positionals[3]}'. arb new takes <key> and an optional [slug].");
        }

        EnsureUniqueGrove(document, config, key);
        List<RepoEntry> repos = repoNames.Select(name => ForestCommands.ResolveRepo(document.Repos, name)).ToList();
        GroveEntry grove = new()
        {
            Name = key,
            Slug = slug,
            Created = DateTime.UtcNow.ToString("O"),
            Repos = repos.Select(r => r.Name).ToList(),
        };

        string grovePath = ForestPaths.GrovePath(document, config, grove);
        if (Directory.Exists(grovePath))
        {
            throw new ArbException(
                "grove-exists",
                $"Grove folder '{grovePath}' already exists.",
                "Choose a different key, or remove the folder before trying again.",
                3);
        }

        string branch = ForestPaths.BranchName(config, grove);
        string? from = options.Value("--from");

        if (options.DryRun)
        {
            string plan = $"Would create grove {key} at {grovePath} on branch {branch} for: {string.Join(", ", grove.Repos)}.";
            WriteSimple(options, plan);
            return 0;
        }

        List<string> warnings = [];

        // AC-X3/X4: a grove.creating hook can block the creation before anything touches disk.
        Extensions.ExtensionRunner.RunEvent(
            Extensions.ExtensionEvents.GroveCreating,
            new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
            warnings);

        List<(string RepoRoot, string TreePath, string Branch)> created = [];
        bool createdGroveDir = false;
        try
        {
            Directory.CreateDirectory(grovePath);
            createdGroveDir = true;

            foreach (RepoEntry repo in repos)
            {
                CreateTree(document, config, grove, repo, branch, from, created);
            }

            document.Groves.Add(grove);
            store.Save(document);
        }
        catch
        {
            Rollback(created, grovePath, createdGroveDir);
            throw;
        }

        // AC-X3: grove.created runs after the grove and all its trees exist.
        Extensions.ExtensionRunner.RunEvent(
            Extensions.ExtensionEvents.GroveCreated,
            new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
            warnings);

        // AC-H7: a new grove gets its herdr workspace right away — auto mode only acts
        // while a server answers, so arb never depends on herdr (AC-H8).
        Herdr.HerdrCli.OnGroveCreated(
            grove.Name,
            grovePath,
            created.Select(c => c.TreePath).ToList(),
            config,
            warnings);

        WriteSimple(options, $"Created grove {key} at {grovePath} on branch {branch} with {repos.Count} tree(s).", warnings);
        return 0;
    }

    public static int AddRepo(CliOptions options, ArboristConfig config)
    {
        string groveInput = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <grove> for arb grove add.");
        string repoInput = options.Positionals.ElementAtOrDefault(3)
            ?? throw CommandLine.UsageError("Missing <repo> for arb grove add.");

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        GroveResolution resolution = ForestPaths.Resolve(document, config, groveInput);
        GroveEntry grove = resolution.Grove;
        RepoEntry repo = ForestCommands.ResolveRepo(document.Repos, repoInput);

        if (grove.Repos.Contains(repo.Name, StringComparer.OrdinalIgnoreCase))
        {
            WriteSimple(options, $"{repo.Name} is already in grove {grove.Name}; no changes made.");
            return 0;
        }

        string branch = ForestPaths.BranchName(config, grove);
        List<(string RepoRoot, string TreePath, string Branch)> created = [];
        try
        {
            CreateTree(document, config, grove, repo, branch, options.Value("--from"), created);
            grove.Repos.Add(repo.Name);
            store.Save(document);
        }
        catch
        {
            Rollback(created, ForestPaths.GrovePath(document, config, grove), createdGroveDir: false);
            throw;
        }

        WriteSimple(options, $"Added {repo.Name} to grove {grove.Name}.");
        return 0;
    }

    public static int RemoveRepo(CliOptions options, ArboristConfig config)
    {
        string groveInput = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <grove> for arb grove remove.");
        string repoInput = options.Positionals.ElementAtOrDefault(3)
            ?? throw CommandLine.UsageError("Missing <repo> for arb grove remove.");

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        GroveResolution resolution = ForestPaths.Resolve(document, config, groveInput);
        GroveEntry grove = resolution.Grove;
        string repoName = ForestPaths.ResolveRepo(grove, repoInput);
        string treePath = ForestPaths.TreePath(document, config, grove, repoName);
        RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase));

        List<string> warnings = [];

        // Removing the last tree removes the grove itself (metadata and workspace files go with
        // it), so a blocking grove.pruning hook gets a chance to stop it first (AC-X3/X4).
        bool lastTree = grove.Repos.Count == 1
            && string.Equals(grove.Repos[0], repoName, StringComparison.OrdinalIgnoreCase);
        if (lastTree)
        {
            Extensions.ExtensionRunner.RunEvent(
                Extensions.ExtensionEvents.GrovePruning,
                new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
                warnings);
        }

        if (!Directory.Exists(treePath))
        {
            WriteSimple(options, $"Tree '{repoName}' in grove '{grove.Name}' is already missing.");
        }
        else
        {
            bool dirty = GitCli.TreeHasChanges(treePath);
            if (dirty && !options.Has("--force"))
            {
                throw new ArbException(
                    "dirty-tree",
                    $"{repoName} at {treePath} has uncommitted changes, so it was not removed from {grove.Name}.",
                    "Commit or stash the changes, then run arb grove remove again, or pass --force.",
                    4);
            }

            string repoRoot = repo?.Path ?? treePath;
            GitResult remove = options.Has("--force")
                ? GitCli.RunToEnd(repoRoot, "worktree", "remove", "--force", treePath)
                : GitCli.WorktreeRemove(repoRoot, treePath);
            if (remove.ExitCode != 0)
            {
                throw new ArbException(
                    "git-failed",
                    $"Could not remove worktree '{treePath}': {GitCli.ErrorLine(remove.StdErr)}",
                    "Check the worktree state with git worktree list, then try again.",
                    5);
            }
        }

        grove.Repos.Remove(repoName);
        string message;
        if (grove.Repos.Count == 0)
        {
            // The last tree is gone: the grove goes with it.
            document.Groves.Remove(grove);
            GroveFolder.Cleanup(ForestPaths.GrovePath(document, config, grove), warnings);
            Extensions.ExtensionRunner.RunEvent(
                Extensions.ExtensionEvents.GrovePruned,
                new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
                warnings);
            message = $"Removed {repoName} from grove {grove.Name}; that was its last tree, so the grove was removed. Local branch was kept.";
        }
        else
        {
            message = $"Removed {repoName} from grove {grove.Name}. Local branch was kept.";
        }

        store.Save(document);
        WriteSimple(options, message, warnings);
        return 0;
    }

    public static int Meta(CliOptions options, ArboristConfig config)
    {
        string action = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Expected 'get' or 'set' after arb grove meta.");
        string groveInput = options.Positionals.ElementAtOrDefault(3)
            ?? throw CommandLine.UsageError("Missing <grove> for arb grove meta.");
        string name = options.Positionals.ElementAtOrDefault(4)
            ?? throw CommandLine.UsageError("Missing metadata <name> for arb grove meta.");
        string? value = options.Positionals.ElementAtOrDefault(5);

        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        GroveEntry grove = ForestPaths.Resolve(document, config, groveInput).Grove;
        string metaPath = Path.Combine(ForestPaths.GrovePath(document, config, grove), ".arborist", "meta.json");

        Dictionary<string, string> data = ReadMeta(metaPath);
        if (action == "get")
        {
            if (!data.TryGetValue(name, out string? found))
            {
                throw new ArbException(
                    "internal",
                    $"Metadata '{name}' is not set on grove '{grove.Name}'.",
                    $"Run arb grove meta set {grove.Name} {name} <value>.",
                    1);
            }

            if (options.Json)
            {
                Console.Out.WriteLine(JsonSerializer.Serialize(
                    new MetaResult { Name = name, Value = found },
                    ArboristJsonContext.Default.MetaResult));
            }
            else
            {
                Console.Out.WriteLine(found);
            }

            return 0;
        }

        if (action == "set")
        {
            if (value is null)
            {
                throw CommandLine.UsageError("Missing <value> for arb grove meta set.");
            }

            data[name] = value;
            Directory.CreateDirectory(Path.GetDirectoryName(metaPath)!);
            string temp = metaPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data, ArboristJsonContext.Default.DictionaryStringString));
            File.Move(temp, metaPath, overwrite: true);
            WriteSimple(options, $"Set {name} on grove {grove.Name}.");
            return 0;
        }

        throw CommandLine.UsageError($"Unknown arb grove meta action '{action}'. Expected get or set.");
    }

    public static int Retitle(CliOptions options, ArboristConfig config)
    {
        string groveInput = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <grove> for arb grove retitle.");
        string slug = options.Positionals.ElementAtOrDefault(3)
            ?? throw CommandLine.UsageError("Missing <slug> for arb grove retitle.");

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        GroveEntry grove = ForestPaths.Resolve(document, config, groveInput).Grove;
        string oldPath = ForestPaths.GrovePath(document, config, grove);
        string? oldSlug = grove.Slug;
        grove.Slug = slug;
        string newPath = ForestPaths.GrovePath(document, config, grove);

        List<string> warnings = [];
        if (config.Groves.FolderSlug && !string.Equals(oldPath, newPath, StringComparison.Ordinal))
        {
            if (Directory.Exists(newPath))
            {
                throw new ArbException(
                    "grove-exists",
                    $"Target folder '{newPath}' already exists.",
                    "Choose a different slug.",
                    3);
            }

            Directory.Move(oldPath, newPath);
            RepairWorktrees(document, config, grove, warnings);
            warnings.Add($"Grove folder renamed to {newPath}. If an IDE has the old folder open, reopen it at the new path.");
            RegenerateWorkspace(oldPath, newPath, oldSlug, grove, config);
        }

        // AC-X3: grove.retitled runs after a key's slug or folder changed.
        Extensions.ExtensionRunner.RunEvent(
            Extensions.ExtensionEvents.GroveRetitled,
            new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
            warnings);

        store.Save(document);
        WriteSimple(options, $"Updated slug of grove {grove.Name} to '{slug}'.", warnings);
        return 0;
    }

    public static void EnsureUniqueGrove(ForestDocument document, ArboristConfig config, string key)
    {
        string normalized = ForestPaths.NormalizeKey(key);
        foreach (GroveEntry existing in document.Groves)
        {
            if (string.Equals(existing.Name, key, StringComparison.Ordinal)
                || string.Equals(ForestPaths.NormalizeKey(existing.Name), normalized, StringComparison.Ordinal))
            {
                throw new ArbException(
                    "grove-exists",
                    $"Grove '{existing.Name}' already exists (conflicts with '{key}').",
                    "Choose a different key, or run arb status to see existing groves.",
                    3);
            }

            string folder = ForestPaths.FolderName(existing, config.Groves.FolderSlug);
            if (string.Equals(folder, key, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArbException(
                    "grove-exists",
                    $"Grove folder '{folder}' already belongs to '{existing.Name}'.",
                    "Choose a different key.",
                    3);
            }
        }
    }

    private static void CreateTree(
        ForestDocument document,
        ArboristConfig config,
        GroveEntry grove,
        RepoEntry repo,
        string branch,
        string? from,
        List<(string RepoRoot, string TreePath, string Branch)> created)
    {
        if (repo.Path is null || !Directory.Exists(repo.Path))
        {
            throw new ArbException(
                "repo-missing",
                $"Repository '{repo.Name}' is not available locally (path: {repo.Path ?? repo.Remote}).",
                "Register a local clone with arb forest add <path>, then try again.",
                7);
        }

        string treePath = ForestPaths.TreePath(document, config, grove, repo.Name);
        if (Directory.Exists(treePath))
        {
            throw new ArbException(
                "grove-exists",
                $"Tree folder '{treePath}' already exists.",
                "Remove or rename it before creating this grove.",
                3);
        }

        string startPoint = from ?? GitCli.ResolveStartPoint(repo.Path, repo.DefaultBranch);
        GitResult result = GitCli.WorktreeAdd(repo.Path, treePath, branch, startPoint);
        if (result.ExitCode != 0)
        {
            throw new ArbException(
                "git-failed",
                $"Could not create worktree for {repo.Name} at {treePath}: {GitCli.ErrorLine(result.StdErr)}",
                "Check the repository and branch name, then run arb new again.",
                5);
        }

        created.Add((repo.Path, treePath, branch));
    }

    private static void Rollback(List<(string RepoRoot, string TreePath, string Branch)> created, string grovePath, bool createdGroveDir)
    {
        for (int i = created.Count - 1; i >= 0; i--)
        {
            var (repoRoot, treePath, branch) = created[i];
            try
            {
                GitCli.WorktreeRemove(repoRoot, treePath);
                GitCli.DeleteBranch(repoRoot, branch);
            }
            catch (Exception)
            {
                // Best-effort rollback; the primary failure is reported to the caller.
            }
        }

        if (createdGroveDir && Directory.Exists(grovePath))
        {
            try
            {
                Directory.Delete(grovePath, recursive: true);
            }
            catch (IOException)
            {
                // Leave any remaining files for the user to inspect.
            }
        }
    }

    /// <summary>Points git at the trees of a grove whose folder moved. The folder has already
    /// moved, so a failure is a warning and the retitle still completes.</summary>
    private static void RepairWorktrees(ForestDocument document, ArboristConfig config, GroveEntry grove, List<string> warnings)
    {
        foreach (string repoName in grove.Repos)
        {
            string treePath = ForestPaths.TreePath(document, config, grove, repoName);
            if (!Directory.Exists(treePath))
            {
                continue;
            }

            string? repoRoot = document.Repos.FirstOrDefault(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase))?.Path;
            string? error = null;
            if (repoRoot is null || !Directory.Exists(repoRoot))
            {
                error = "its source repository is missing";
            }
            else
            {
                try
                {
                    GitResult repair = GitCli.WorktreeRepair(repoRoot, treePath);
                    error = repair.ExitCode == 0 ? null : GitCli.ErrorLine(repair.StdErr);
                }
                catch (ArbException exception)
                {
                    error = exception.Message;
                }
            }

            if (error is not null)
            {
                warnings.Add($"Git still has the old path of {treePath}: {error}. In the source repository, run: git worktree repair \"{treePath}\"");
            }
        }
    }

    private static void RegenerateWorkspace(
        string oldPath,
        string newPath,
        string? oldSlug,
        GroveEntry grove,
        ArboristConfig config)
    {
        if (!Directory.Exists(newPath))
        {
            return;
        }

        string oldName = ForestPaths.FolderName(
            new GroveEntry { Name = grove.Name, Slug = oldSlug },
            config.Groves.FolderSlug);
        string newName = ForestPaths.FolderName(grove, config.Groves.FolderSlug);

        foreach (string file in Directory.GetFiles(newPath, "*.code-workspace"))
        {
            string text = File.ReadAllText(file);
            try
            {
                WorkspaceDocument? workspace = JsonSerializer.Deserialize(text, OpenJsonContext.Default.WorkspaceDocument);
                if (workspace is not null)
                {
                    WorkspaceDocument updated = new()
                    {
                        Settings = workspace.Settings,
                        Extensions = workspace.Extensions,
                        Folders = workspace.Folders.Select(folder => new WorkspaceFolder
                        {
                            Path = folder.Path.StartsWith(oldPath + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                ? Path.Combine(newPath, folder.Path[(oldPath.Length + 1)..])
                                : folder.Path,
                        }).ToList(),
                    };
                    text = JsonSerializer.Serialize(updated, OpenJsonContext.Default.WorkspaceDocument);
                }
            }
            catch (JsonException)
            {
                // Leave unrecognized workspace files untouched.
            }

            string targetName = string.Equals(
                Path.GetFileName(file),
                $"{oldName}.code-workspace",
                StringComparison.OrdinalIgnoreCase)
                    ? $"{newName}.code-workspace"
                    : Path.GetFileName(file);
            string target = Path.Combine(newPath, targetName);
            if (!string.Equals(file, target, StringComparison.Ordinal))
            {
                string temp = target + ".tmp";
                File.WriteAllText(temp, text);
                File.Move(temp, target, overwrite: true);
                File.Delete(file);
            }
            else
            {
                File.WriteAllText(file, text);
            }
        }
    }

    private static Dictionary<string, string> ReadMeta(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), ArboristJsonContext.Default.DictionaryStringString)
                ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void WriteSimple(CliOptions options, string message, List<string>? warnings = null)
    {
        warnings ??= [];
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
    }
}
