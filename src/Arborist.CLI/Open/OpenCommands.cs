using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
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

internal static class OpenCommands
{
    public static int Execute(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        string input = options.Positionals.ElementAtOrDefault(1)
            ?? Navigation.NavigationCommands.CurrentGrove(document, config)
            ?? throw CommandLine.UsageError("Missing <grove> for arb open.");
        GroveEntry grove = Navigation.NavigationCommands.ResolveWithPicker(document, config, input, options).Grove;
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

        if (options.Has("--herdr") && config.Herdr.Enabled != "never" && CommandExists("herdr"))
        {
            Herdr.CreateWorkspace(grove.Name, treePaths, warnings);
        }
        else if (options.Has("--herdr"))
        {
            warnings.Add("herdr is not installed or disabled; opened the configured IDE instead.");
        }

        if (!options.DryRun)
        {
            LaunchIde(options.Value("--ide"), config, grovePath, workspacePath, warnings);

            // AC-X3: grove.opened runs after arb open launches the IDE.
            Extensions.ExtensionRunner.RunEvent(
                Extensions.ExtensionEvents.GroveOpened,
                new Extensions.ExtensionContext { Document = document, Config = config, Grove = grove },
                warnings);
        }

        string message = $"Opened grove {grove.Name}.";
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

    private static void LaunchIde(string? requested, ArboristConfig config, string grovePath, string workspacePath, List<string> warnings)
    {
        string? ide = requested ?? config.Open.Ide;
        if (string.IsNullOrWhiteSpace(ide))
        {
            ide = new[] { "code", "rider", "devenv" }.FirstOrDefault(CommandExists);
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

internal static class Herdr
{
    public static void CreateWorkspace(string key, List<string> treePaths, List<string> warnings)
    {
        ProcessStartInfo startInfo = new("herdr")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("workspace");
        startInfo.ArgumentList.Add("create");
        startInfo.ArgumentList.Add(key);
        foreach (string tree in treePaths)
        {
            startInfo.ArgumentList.Add("--pane");
            startInfo.ArgumentList.Add(tree);
        }

        try
        {
            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("herdr could not be started");
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit(5000);
            if (process.ExitCode == 0)
            {
                warnings.Add($"Created herdr workspace '{key}' with {treePaths.Count} tree pane(s).");
            }
            else
            {
                warnings.Add($"herdr workspace creation failed: {error.Trim()}");
            }
        }
        catch (Exception e)
        {
            warnings.Add($"herdr workspace creation failed: {e.Message}");
        }
    }
}
