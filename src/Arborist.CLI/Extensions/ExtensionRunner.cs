using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.State;

namespace Arborist.CLI.Extensions;

/// <summary>The lifecycle events extensions may hook. Blocking events can abort an operation (AC-X3/X4).</summary>
internal static class ExtensionEvents
{
    public const string ForestRepoAdded = "forest.repo-added";
    public const string GroveCreating = "grove.creating";
    public const string GroveCreated = "grove.created";
    public const string GroveOpened = "grove.opened";
    public const string GroveSynced = "grove.synced";
    public const string GrovePruning = "grove.pruning";
    public const string GrovePruned = "grove.pruned";
    public const string GroveRetitled = "grove.retitled";

    public static bool IsBlocking(string eventName)
        => eventName is GroveCreating or GrovePruning;
}

internal sealed class ExtensionContext
{
    public string Event { get; init; } = string.Empty;

    public ForestDocument Document { get; init; } = null!;

    public ArboristConfig Config { get; init; } = null!;

    public GroveEntry? Grove { get; init; }

    public RepoEntry? Repo { get; init; }
}

/// <summary>
/// Runs extension hooks: argv arrays (never shell strings), stdin closed, working directory set
/// to the extension folder, ARB_* variables plus ARB_CONTEXT_JSON for the payload (AC-X3).
/// Commands get the same folder and variables, but own the terminal (AC-X6).
/// </summary>
internal static class ExtensionRunner
{
    private const int DefaultTimeoutSeconds = 30;

    /// <summary>
    /// Runs every enabled, trusted hook for the event in install order. A non-zero exit on a
    /// blocking event aborts the operation with exit code 4 and error `extension-blocked`
    /// (AC-X4); any other failure is a warning that never changes the exit code. A hook that
    /// runs past its timeout is stopped and reported as a warning (AC-X5).
    /// </summary>
    public static void RunEvent(string eventName, ExtensionContext context, List<string> warnings)
    {
        List<(ExtensionRecord Record, ExtensionManifest Manifest)> runnable =
            ExtensionRegistry.Runnable(ExtensionRegistry.Load(), context.Config, warnings);
        bool blocking = ExtensionEvents.IsBlocking(eventName);

        foreach ((ExtensionRecord record, ExtensionManifest manifest) in runnable)
        {
            foreach (ExtensionHook hook in manifest.Hooks.Where(h => string.Equals(h.On, eventName, StringComparison.Ordinal)))
            {
                RunHook(record, hook, eventName, context, warnings, out bool failed);
                if (failed && blocking)
                {
                    throw new ArbException(
                        "extension-blocked",
                        $"Extension '{record.Id}' blocked {eventName} for grove '{context.Grove?.Name ?? "-"}'.",
                        "Check the extension's output, or disable it with arb ext disable " + record.Id + ".",
                        4);
                }
            }
        }
    }

    /// <summary>Runs a command the user asked for: arb's own stdio, no timeout, and the command's
    /// exit code as the result.</summary>
    public static int RunCommand(
        ExtensionRecord record,
        ExtensionCommandSpec command,
        IEnumerable<string> arguments,
        ExtensionContext context)
    {
        ProcessStartInfo startInfo = StartInfo(record, command.Run.Concat(arguments), context.Event, context);

        // Ctrl+C reaches the command too; arb waits for it to decide what to do.
        using PosixSignalRegistration interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => c.Cancel = true);
        using PosixSignalRegistration quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, c => c.Cancel = true);
        try
        {
            using Process process = Process.Start(startInfo)!;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ArbException(
                "ext-failed",
                $"Extension '{record.Id}' command '{command.Name}' could not run: {command.Run[0]}.",
                $"Check that {command.Run[0]} exists and can be executed.",
                1);
        }
    }

    private static void RunHook(
        ExtensionRecord record,
        ExtensionHook hook,
        string eventName,
        ExtensionContext context,
        List<string> warnings,
        out bool failed)
    {
        failed = false;
        int timeoutSeconds = hook.TimeoutSeconds ?? DefaultTimeoutSeconds;
        ProcessStartInfo startInfo = StartInfo(record, hook.Run, eventName, context);
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardInput = true;

        try
        {
            using Process process = Process.Start(startInfo)
                ?? throw new ArbException("internal", $"Could not start '{startInfo.FileName}' for extension '{record.Id}'.", string.Empty, 1);
            process.StandardInput.Close(); // AC-X3: stdin is closed.

            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(timeoutSeconds * 1000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                warnings.Add($"Extension '{record.Id}' hook {eventName} was stopped after {timeoutSeconds}s.");
                return;
            }

            string output = $"{stdout.Result}{stderr.Result}".Trim();
            if (process.ExitCode != 0)
            {
                failed = true;
                string detail = output.Length > 0 ? $" {FirstLine(output)}" : string.Empty;
                warnings.Add($"Extension '{record.Id}' hook {eventName} exited with {process.ExitCode}.{detail}");
            }
            else if (output.Length > 0)
            {
                warnings.Add($"Extension '{record.Id}': {FirstLine(output)}");
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            failed = true;
            warnings.Add($"Extension '{record.Id}' hook {eventName} could not run: {hook.Run[0]} ({e.Message})");
        }
    }

    private static ProcessStartInfo StartInfo(
        ExtensionRecord record,
        IEnumerable<string> run,
        string eventName,
        ExtensionContext context)
    {
        string executable = run.First();
        ProcessStartInfo startInfo = new() { UseShellExecute = false, WorkingDirectory = record.Path };

        if (!Path.IsPathRooted(executable))
        {
            // Relative names and paths resolve against the extension folder first, then PATH.
            string local = Path.Combine(record.Path, executable);
            if (File.Exists(local))
            {
                executable = local;
                TryMakeExecutable(local);
            }
        }

        startInfo.FileName = executable;
        foreach (string argument in run.Skip(1))
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["ARB_BIN"] = Environment.ProcessPath ?? "arb";
        startInfo.Environment["ARB_EVENT"] = eventName;
        startInfo.Environment["ARB_EXT_ID"] = record.Id;
        startInfo.Environment["ARB_FOREST_ROOT"] = ConfigStore.ForestRoot(context.Config);
        startInfo.Environment["ARB_GROVE_KEY"] = context.Grove?.Name ?? string.Empty;
        startInfo.Environment["ARB_GROVE_PATH"] = context.Grove is null
            ? string.Empty
            : ForestPaths.GrovePath(context.Document, context.Config, context.Grove);
        string stateDir = Path.Combine(StateStore.ResolveHome(), "extensions-state", record.Id);
        Directory.CreateDirectory(stateDir);
        startInfo.Environment["ARB_EXT_CONFIG_DIR"] = stateDir;
        startInfo.Environment["ARB_EXT_STATE_DIR"] = stateDir;
        startInfo.Environment["ARB_CONTEXT_JSON"] = BuildContextJson(eventName, context, record.Id);
        return startInfo;
    }

    /// <summary>AC-X3: one JSON document with the event, forest root, grove, and the extension's config table.</summary>
    private static string BuildContextJson(string eventName, ExtensionContext context, string extensionId)
    {
        JsonObject root = new()
        {
            ["event"] = eventName,
            ["forestRoot"] = ConfigStore.ForestRoot(context.Config),
        };

        if (context.Grove is not null)
        {
            root["grove"] = new JsonObject
            {
                ["key"] = context.Grove.Name,
                ["slug"] = context.Grove.Slug,
                ["path"] = ForestPaths.GrovePath(context.Document, context.Config, context.Grove),
                ["metadata"] = ReadMetadata(context.Grove, context),
                ["trees"] = new JsonArray(context.Grove.Repos.Select(repoName => (JsonNode)new JsonObject
                {
                    ["repository"] = repoName,
                    ["path"] = ForestPaths.TreePath(context.Document, context.Config, context.Grove, repoName),
                    ["branch"] = ForestPaths.BranchName(context.Config, context.Grove),
                }).ToArray()),
            };
        }

        if (context.Repo is not null)
        {
            root["repo"] = new JsonObject
            {
                ["name"] = context.Repo.Name,
                ["path"] = context.Repo.Path,
                ["remote"] = context.Repo.Remote,
                ["provider"] = context.Repo.Provider,
                ["defaultBranch"] = context.Repo.DefaultBranch,
            };
        }

        JsonObject? extensionConfig = ReadExtensionConfig(context.Config, extensionId);
        if (extensionConfig is not null)
        {
            root["config"] = extensionConfig;
        }

        return root.ToJsonString();
    }

    private static JsonObject? ReadMetadata(GroveEntry grove, ExtensionContext context)
    {
        string path = Path.Combine(
            ForestPaths.GrovePath(context.Document, context.Config, grove),
            ".arborist",
            "meta.json");
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            JsonNode? node = JsonNode.Parse(File.ReadAllText(path));
            return node as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Reads [extensions.&lt;id&gt;] from config.toml so each extension gets its own table (AC-X15).</summary>
    private static JsonObject? ReadExtensionConfig(ArboristConfig config, string? extensionId)
    {
        if (extensionId is null)
        {
            return null;
        }

        string path = ConfigStore.ConfigPath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            Tomlyn.Model.TomlTable? root = Tomlyn.TomlSerializer.Deserialize<Tomlyn.Model.TomlTable>(
                File.ReadAllText(path),
                ExtensionManifestContext.Default.TomlTable);
            if (root is not null
                && root.TryGetValue("extensions", out object? extensionsValue)
                && extensionsValue is Tomlyn.Model.TomlTable extensions
                && extensions.TryGetValue(extensionId, out object? tableValue)
                && tableValue is Tomlyn.Model.TomlTable table)
            {
                return TomlToJson(table);
            }

            return null;
        }
        catch (Exception e) when (e is Tomlyn.TomlException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static JsonObject TomlToJson(Tomlyn.Model.TomlTable table)
    {
        JsonObject json = [];
        foreach (KeyValuePair<string, object> pair in table)
        {
            json[pair.Key] = ValueToJson(pair.Value);
        }

        return json;
    }

    private static JsonNode? ValueToJson(object? value)
        => value switch
        {
            Tomlyn.Model.TomlTable table => TomlToJson(table),
            Tomlyn.Model.TomlArray array => new JsonArray(array.Select(ValueToJson).ToArray()),
            string text => JsonValue.Create(text),
            bool flag => JsonValue.Create(flag),
            long number => JsonValue.Create(number),
            double number => JsonValue.Create(number),
            int number => JsonValue.Create(number),
            _ => JsonValue.Create(value?.ToString() ?? string.Empty),
        };

    private static void TryMakeExecutable(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                // Add the execute bits without disturbing the existing permissions.
                File.SetUnixFileMode(
                    path,
                    File.GetUnixFileMode(path)
                        | System.IO.UnixFileMode.UserExecute
                        | System.IO.UnixFileMode.GroupExecute
                        | System.IO.UnixFileMode.OtherExecute);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Best effort; the hook reports a clear error if it cannot run.
        }
    }

    private static string FirstLine(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
}
