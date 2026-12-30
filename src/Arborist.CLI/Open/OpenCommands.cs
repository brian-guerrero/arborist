using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Open;

internal sealed class WorkspaceDocument
{
    [JsonPropertyName("folders")]
    public List<WorkspaceFolder> Folders { get; init; } = [];

    [JsonPropertyName("settings")]
    public Dictionary<string, string> Settings { get; init; } = [];

    [JsonPropertyName("extensions")]
    public WorkspaceExtensions Extensions { get; init; } = new();
}

internal sealed class WorkspaceFolder
{
    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;
}

internal sealed class WorkspaceExtensions
{
    [JsonPropertyName("recommendations")]
    public List<string> Recommendations { get; init; } = [];
}

[JsonSerializable(typeof(WorkspaceDocument))]
internal partial class OpenJsonContext : JsonSerializerContext;

/// <summary>Problems are the warnings that say something went wrong; the others are notes.</summary>
internal sealed record OpenResult(string Message, List<string> Warnings, List<string> Problems);

internal static class OpenCommands
{
    public static int Execute(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        string input = options.Positionals.ElementAtOrDefault(1)
            ?? Navigation.NavigationCommands.CurrentGrove(document, config)
            ?? throw CommandLine.UsageError("Missing <grove> for arb open.");

        OpenResult result = OpenGrove(
            document,
            config,
            Navigation.NavigationCommands.ResolveWithPicker(document, config, input, options).Grove.Name,
            options.Value("--ide"),
            options.Has("--herdr"),
            options.DryRun);

        if (options.Json)
        {
            OutputWriter.WriteJson(
                new SimpleResult { Message = result.Message, Warnings = result.Warnings },
                ArboristJsonContext.Default.SimpleResult);
        }
        else
        {
            OutputWriter.WriteMessage(result.Message, options.Quiet);
            foreach (string warning in result.Warnings)
            {
                OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
            }
        }

        return 0;
    }

    /// <summary>
    /// Opens one grove by key: generates the workspace file, optionally creates the herdr
    /// workspace, launches the IDE, and fires grove.opened. Returns the message and warnings
    /// so callers that cannot print (the interactive dashboard) can show them inline.
    /// </summary>
    public static OpenResult OpenGrove(
        ForestDocument document,
        ArboristConfig config,
        string groveName,
        string? ide,
        bool herdr,
        bool dryRun)
    {
        GroveEntry grove = ForestPaths.Resolve(document, config, groveName).Grove;
        string grovePath = ForestPaths.GrovePath(document, config, grove);
        List<string> treePaths = grove.Repos
            .Select(r => ForestPaths.TreePath(document, config, grove, r))
            .ToList();

        string workspacePath = Path.Combine(grovePath, $"{ForestPaths.FolderName(grove, config.Groves.FolderSlug)}.code-workspace");
        if (Directory.Exists(grovePath))
        {
            WorkspaceDocument workspace = new()
            {
                Folders = treePaths.Select(p => new WorkspaceFolder { Path = p }).ToList(),
            };
            string temp = workspacePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(workspace, OpenJsonContext.Default.WorkspaceDocument));
            File.Move(temp, workspacePath, overwrite: true);
        }

        List<string> warnings = [];
        if (Directory.Exists(grovePath))
        {
            warnings.Add($"Generated workspace file at {workspacePath}.");
        }

        int notes = warnings.Count;

        // AC-O3/AC-H5: --herdr focuses the grove's workspace or creates it (one pane per tree
        // plus the status pane). The IDE only launches when herdr could not do it (AC-H8).
        // A dry run generates files only and never talks to herdr.
        bool openedHerdr = false;
        if (herdr && !dryRun && config.Herdr.Enabled != "never" && CommandExists("herdr"))
        {
            if (Herdr.HerdrCli.ServerRunning())
            {
                openedHerdr = Herdr.HerdrCli.OpenGroveWorkspace(grove.Name, grovePath, treePaths, config, warnings);
            }
            else
            {
                warnings.Add("No herdr server is running; opened the configured IDE instead. Start herdr first.");
            }
        }
        else if (herdr)
        {
            warnings.Add("herdr is not installed or disabled; opened the configured IDE instead.");
        }

        if (!dryRun)
        {
            if (!openedHerdr)
            {
                LaunchIde(ide, config, grovePath, workspacePath, warnings);
            }

            // AC-X3: grove.opened runs after arb open launches the IDE.
            Extensions.ExtensionRunner.RunEvent(
                Extensions.ExtensionEvents.GroveOpened,
                new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
                warnings);
        }

        return new OpenResult($"Opened grove {grove.Name}.", warnings, warnings[notes..]);
    }

    /// <summary>Editor commands looked for when [open] ide is unset, in order of preference.</summary>
    internal static readonly string[] KnownIdes = ["zeditor", "zed", "code", "rider", "devenv"];

    private static void LaunchIde(string? requested, ArboristConfig config, string grovePath, string workspacePath, List<string> warnings)
    {
        string? ide = requested ?? config.Open.Ide;
        if (string.IsNullOrWhiteSpace(ide))
        {
            ide = KnownIdes.FirstOrDefault(CommandExists);
            if (ide is not null)
            {
                ConfigStore.SetIde(ide);
            }
        }

        if (ide is null)
        {
            warnings.Add($"No IDE found; generated {workspacePath} so you can open it manually.");
            return;
        }

        // "zed" names the editor; its command is zeditor on several Linux distributions, where
        // `zed` can be the ZFS event daemon instead.
        if (ide == "zed" && CommandExists("zeditor"))
        {
            ide = "zeditor";
        }

        string arguments = ide is "code" or "code-insiders" ? workspacePath : grovePath;
        try
        {
            ProcessStartInfo startInfo = new(ide)
            {
                UseShellExecute = OperatingSystem.IsWindows(),
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add(arguments);
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                warnings.Add($"Could not launch {ide}; generated {workspacePath}.");
            }
        }
        catch (Exception)
        {
            warnings.Add($"Could not launch {ide}; generated {workspacePath}.");
        }
    }

    internal static bool CommandExists(string name)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string ext in OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" })
            {
                if (File.Exists(Path.Combine(dir, name + ext)))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
