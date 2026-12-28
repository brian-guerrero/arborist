using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Agents;

internal static class AgentsCommands
{
    public const string Version = "1.0.0";

    private const string SkillMd = """
        ---
        name: arborist
        description: Use when working with groves, the forest, git worktrees across multiple repositories, or starting, checking, jumping to, syncing, and cleaning up multi-repo feature work.
        ---

        <!-- arb-version: 1.0.0 -->

        # Arborist (arb)

        arb manages a forest of git repositories and groves: one folder per feature holding a worktree for every repository the feature touches.

        ## Rules
        - Always pass `--json` when reading state (`arb status --json`, `arb forest list --json`).
        - Run `arb prune` as a dry run first and show the candidate list before considering `--apply`.
        - Never use `--force` flags.
        - Report why arb refused an action instead of working around it.

        ## Task list
        - Check status: `arb status --json`
        - Start a grove: `arb new <key> "Title" --repos a,b`
        - Locate a tree: `arb path <grove> [repo]`
        - Sync a grove: `arb sync <grove>`
        - Inspect prune candidates: `arb prune`

        See `reference.md` for the full command and JSON contract.
        """;

    private const string ReferenceMd = """
        # Arborist reference

        <!-- arb-version: 1.0.0 -->

        ## Commands
        - `arb forest add <path|url> [--name <name>] [--provider <github|gitlab|azure|none>]`
        - `arb forest list|remove <repo>|rebuild`
        - `arb init [bash|zsh|fish|pwsh] [--yes] [--root <dir>]`
        - `arb new <key> [slug] --repos <a,b> [--from <branch>]`
        - `arb grove add|remove <grove> <repo>`, `arb grove meta get|set <grove> <name> [value]`
        - `arb status [grove] [--offline] [--json]`, `arb prompt`
        - `arb path <grove> [repo]`, `arb go [grove]`
        - `arb open [grove] [--ide <ide>] [--herdr]`
        - `arb sync [grove]`, `arb rebase [grove] [--continue|--abort]`
        - `arb prune [--apply] [--keep-branch] [--older-than <days>]`, `arb undo`
        - `arb doctor`, `arb skill install|update|uninstall [--project]`

        ## Exit codes
        0 success, 1 unexpected, 2 usage/ambiguous, 3 exists, 4 safety refusal, 5 git failure, 6 state locked, 7 not found.
        """;

    public static int Skill(CliOptions options)
    {
        string action = options.Positionals.ElementAtOrDefault(1)
            ?? throw CommandLine.UsageError("Expected install, update, or uninstall after arb skill.");
        string baseDir = options.Has("--project")
            ? Path.Combine(Directory.GetCurrentDirectory(), ".claude", "skills", "arborist")
            : Path.Combine(StateStore.ExpandHome("~"), ".claude", "skills", "arborist");
        string skillPath = Path.Combine(baseDir, "SKILL.md");
        string referencePath = Path.Combine(baseDir, "reference.md");

        string message;
        switch (action)
        {
            case "install":
                if (File.Exists(skillPath))
                {
                    message = $"Skill already installed at {baseDir}; run arb skill update to refresh it.";
                    break;
                }

                WriteSkill(baseDir, skillPath, referencePath);
                message = $"Installed Claude skill at {baseDir}.";
                break;
            case "update":
                WriteSkill(baseDir, skillPath, referencePath);
                message = $"Updated Claude skill at {baseDir}.";
                break;
            case "uninstall":
                if (!File.Exists(skillPath) && !File.Exists(referencePath))
                {
                    message = $"No Claude skill installed at {baseDir}.";
                    break;
                }

                if (File.Exists(skillPath))
                {
                    File.Delete(skillPath);
                }

                if (File.Exists(referencePath))
                {
                    File.Delete(referencePath);
                }

                if (Directory.Exists(baseDir) && !Directory.EnumerateFileSystemEntries(baseDir).Any())
                {
                    Directory.Delete(baseDir);
                }

                message = $"Removed Claude skill from {baseDir}.";
                break;
            default:
                throw CommandLine.UsageError($"Unknown arb skill action '{action}'. Expected install, update, or uninstall.");
        }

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

    public static int Doctor(CliOptions options, ArboristConfig config)
    {
        List<string> warnings = [];
        string gitVersion = GitCli.Run(5000, null, "--version").StdOut;
        if (gitVersion.Length == 0)
        {
            throw new ArbException(
                "git-failed",
                "git was not found on PATH.",
                "Install git 2.30 or newer and make sure it is on PATH.",
                5);
        }

        Match match = Regex.Match(gitVersion, @"(\d+)\.(\d+)");
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out int major)
            || !int.TryParse(match.Groups[2].Value, out int minor)
            || major < 2 || (major == 2 && minor < 30))
        {
            throw new ArbException(
                "git-failed",
                $"git {gitVersion} is older than the required 2.30.",
                "Upgrade to git 2.30 or newer (https://git-scm.com/downloads).",
                5);
        }

        string home = StateStore.ResolveHome();
        if (File.Exists(Path.Combine(home, "config.toml")))
        {
            try
            {
                ConfigStore.Load();
            }
            catch (ArbException)
            {
                warnings.Add($"{Path.Combine(home, "config.toml")} is invalid TOML.");
            }
        }

        try
        {
            using StateStore store = StateStore.OpenReadOnly();
            _ = store.Load();
        }
        catch (ArbException e)
        {
            warnings.Add(e.Message);
        }

        string installedSkill = Path.Combine(StateStore.ExpandHome("~"), ".claude", "skills", "arborist", "SKILL.md");
        if (File.Exists(installedSkill))
        {
            Match version = Regex.Match(File.ReadAllText(installedSkill), @"<!-- arb-version: ([^ ]+) -->");
            if (version.Success && version.Groups[1].Value != Version)
            {
                warnings.Add($"Installed Claude skill is version {version.Groups[1].Value}, but arb is {Version}. Run arb skill update.");
            }
        }

        foreach (string shell in new[] { "bash", "zsh", "fish", "pwsh" })
        {
            CheckShellIntegration(shell, warnings);
        }

        foreach (string optional in new[] { "gh", "herdr" })
        {
            if (!Open.OpenCommands.CommandExists(optional))
            {
                warnings.Add($"Optional tool '{optional}' is not installed; its integration is disabled.");
            }
        }

        // One editor is enough; the ones the user does not use are not worth a warning.
        if (string.IsNullOrWhiteSpace(config.Open.Ide) && !Open.OpenCommands.KnownIdes.Any(Open.OpenCommands.CommandExists))
        {
            warnings.Add("No known editor (Zed, VS Code, Rider, Visual Studio) is installed; set [open] ide to the command arb open should run.");
        }

        // AC-H8: a present-but-unconfigured herdr says so in doctor instead of failing silently.
        if (Open.OpenCommands.CommandExists("herdr"))
        {
            if (!Herdr.HerdrCli.Wanted(config))
            {
                warnings.Add("herdr integration is disabled ([herdr] enabled = \"never\").");
            }
            else if (!Herdr.HerdrCli.PluginInstalled())
            {
                warnings.Add("The arborist herdr plugin is not linked; panes and actions are unavailable. Run: herdr plugin link <arborist-checkout>/integrations/herdr");
            }

            if (!Herdr.HerdrCli.ServerRunning())
            {
                warnings.Add("No herdr server is running; arb will skip herdr workspaces until herdr is started.");
            }
        }

        string message = $"arb {Version}, {gitVersion}. Config directory: {home}.";
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new DoctorResult { Message = message, Warnings = warnings },
                AgentsJsonContext.Default.DoctorResult);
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

    private static void WriteSkill(string baseDir, string skillPath, string referencePath)
    {
        Directory.CreateDirectory(baseDir);
        File.WriteAllText(skillPath, SkillMd);
        File.WriteAllText(referencePath, ReferenceMd);
    }

    private static void CheckShellIntegration(string shell, List<string> warnings)
    {
        string userHome = StateStore.ExpandHome("~");
        string[] paths = shell switch
        {
            "bash" => [Path.Combine(userHome, ".bashrc"), Path.Combine(userHome, ".bash_profile")],
            "zsh" => [Path.Combine(userHome, ".zshrc")],
            "fish" => [Path.Combine(userHome, ".config", "fish", "config.fish")],
            "pwsh" => [Path.Combine(userHome, ".config", "powershell", "Microsoft.PowerShell_profile.ps1")],
            _ => [],
        };

        string? installed = paths.FirstOrDefault(p => File.Exists(p) && File.ReadAllText(p).Contains("arborist shell integration", StringComparison.Ordinal));
        if (installed is null)
        {
            warnings.Add($"Shell integration for {shell} was not found; run arb init {shell} and source the output.");
            return;
        }

        // The wrapper only recently stopped capturing stdout (which hid the go picker); an
        // integration without the result-file protocol is from an older arb and should be
        // refreshed (AC-N2).
        if (!File.ReadAllText(installed).Contains("ARB_RESULT_FILE", StringComparison.Ordinal))
        {
            warnings.Add($"Shell integration for {shell} is from an older arb (no ARB_RESULT_FILE protocol); run arb init {shell} and source the output, or `arb go` will not open the picker.");
        }
    }
}

internal sealed class DoctorResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

[JsonSerializable(typeof(DoctorResult))]
internal partial class AgentsJsonContext : JsonSerializerContext;
