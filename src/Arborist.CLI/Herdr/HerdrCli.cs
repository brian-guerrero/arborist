using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using Arborist.CLI.Config;

namespace Arborist.CLI.Herdr;

/// <summary>
/// The first-class herdr integration (AC-H1..H8). arb focuses or creates one herdr workspace
/// per grove — one terminal pane per tree plus the arborist plugin's status pane — closes it
/// when the grove goes, and treats herdr as strictly optional: no binary, no server, or a
/// failed call never fails an arb command, it only adds a warning (AC-H8).
/// </summary>
internal static class HerdrCli
{
    /// <summary>herdr is a candidate integration unless [herdr] enabled = "never".</summary>
    public static bool Wanted(ArboristConfig config)
        => config.Herdr.Enabled != "never";

    /// <summary>AC-H7: with a server reachable and herdr enabled, a new grove gets its workspace.</summary>
    public static void OnGroveCreated(
        string groveKey,
        string grovePath,
        List<string> treePaths,
        ArboristConfig config,
        List<string> warnings)
    {
        if (!Open.OpenCommands.CommandExists("herdr") || config.Herdr.Enabled == "never")
        {
            return;
        }

        // "auto" creates the workspace only while a server is reachable, so arb behaves the
        // same with and without herdr installed (AC-H8); "always" asks for one and warns.
        if (!ServerRunning())
        {
            if (config.Herdr.Enabled == "always")
            {
                warnings.Add("No herdr server is running, so grove workspace creation was skipped.");
            }

            return;
        }

        CreateGroveWorkspace(groveKey, grovePath, treePaths, config, warnings);
    }

    /// <summary>AC-O3/AC-H5: focus the grove's workspace or create it with one pane per tree
    /// plus the status pane. Returns false when herdr did not handle the open.</summary>
    public static bool OpenGroveWorkspace(
        string groveKey,
        string grovePath,
        List<string> treePaths,
        ArboristConfig config,
        List<string> warnings)
    {
        if (!ServerRunning())
        {
            warnings.Add("No herdr server is running; start herdr (or attach your session) first.");
            return false;
        }

        string? existing = FindWorkspace(groveKey);
        if (existing is not null)
        {
            HerdrResult focus = Run(5000, "workspace", "focus", existing);
            if (focus.ExitCode == 0)
            {
                warnings.Add($"Focused existing herdr workspace '{groveKey}'.");
                return true;
            }

            warnings.Add($"Could not focus herdr workspace '{groveKey}': {ErrorMessage(focus)}");
            return false;
        }

        return CreateGroveWorkspace(groveKey, grovePath, treePaths, config, warnings);
    }

    /// <summary>AC-H7: the grove is gone; close its herdr workspace if one is open. Skipped
    /// entirely when herdr is disabled or no server answers, so prune stays herdr-free
    /// outside a running herdr (AC-H8).</summary>
    public static void CloseGroveWorkspace(ArboristConfig config, string groveKey, List<string> warnings)
    {
        if (!Wanted(config) || !Open.OpenCommands.CommandExists("herdr") || !ServerRunning())
        {
            return;
        }

        string? existing = FindWorkspace(groveKey);
        if (existing is null)
        {
            return;
        }

        HerdrResult close = Run(5000, "workspace", "close", existing);
        if (close.ExitCode == 0)
        {
            warnings.Add($"Closed herdr workspace '{groveKey}'.");
        }
        else
        {
            warnings.Add($"Could not close herdr workspace '{groveKey}': {ErrorMessage(close)}");
        }
    }

    /// <summary>True when a herdr server is reachable through the herdr CLI.</summary>
    public static bool ServerRunning()
    {
        if (!Open.OpenCommands.CommandExists("herdr"))
        {
            return false;
        }

        // With no server the CLI exits 1 and prints {"error":{"code":"server_not_running",...}}.
        HerdrResult result = Run(3000, "workspace", "list");
        return result.ExitCode == 0;
    }

    /// <summary>True when the arborist plugin is linked and enabled in herdr.</summary>
    public static bool PluginInstalled()
    {
        HerdrResult result = Run(5000, "plugin", "list", "--json");
        if (result.ExitCode != 0)
        {
            return false;
        }

        try
        {
            HerdrPluginListResponse? response = JsonSerializer.Deserialize(
                result.StdOut,
                HerdrJsonContext.Default.HerdrPluginListResponse);
            return response?.Result?.Plugins?.Any(p => p.PluginId == "arborist" && p.Enabled) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Creates the grove's workspace: the root pane is the first tree, each further
    /// tree splits a pane to the right, then the plugin status pane joins the layout (AC-H5).</summary>
    private static bool CreateGroveWorkspace(
        string groveKey,
        string grovePath,
        List<string> treePaths,
        ArboristConfig config,
        List<string> warnings)
    {
        if (treePaths.Count == 0)
        {
            return false;
        }

        HerdrResult create = Run(10000, "workspace", "create", "--cwd", treePaths[0], "--label", groveKey, "--no-focus");
        if (create.ExitCode != 0)
        {
            warnings.Add($"herdr workspace creation failed: {ErrorMessage(create)}");
            return false;
        }

        string? lastPane = ParsePaneId(create.StdOut, HerdrJsonContext.Default.HerdrCreateResponse, r => r.Result?.RootPane?.PaneId);
        if (lastPane is null)
        {
            warnings.Add($"herdr created workspace '{groveKey}' but its pane id could not be read.");
            return true;
        }

        foreach (string tree in treePaths.Skip(1))
        {
            HerdrResult split = Run(10000, "pane", "split", lastPane, "--direction", "right", "--cwd", tree);
            if (split.ExitCode != 0)
            {
                warnings.Add($"herdr pane for {tree} failed: {ErrorMessage(split)}");
                continue;
            }

            lastPane = ParsePaneId(split.StdOut, HerdrJsonContext.Default.HerdrSplitResponse, r => r.Result?.Pane?.PaneId) ?? lastPane;
        }

        warnings.Add($"Created herdr workspace '{groveKey}' with {treePaths.Count} tree pane(s).");
        if (config.Herdr.StatusPane)
        {
            OpenStatusPane(groveKey, grovePath, lastPane, warnings);
        }

        return true;
    }

    /// <summary>AC-H3: opens the plugin's status pane into the grove's workspace. The pane
    /// command is started by herdr with the server's environment plus ARB_GROVE_KEY; no
    /// --cwd is passed, because the manifest's relative command resolves against the
    /// plugin root, not the pane's directory.</summary>
    private static void OpenStatusPane(string groveKey, string grovePath, string targetPane, List<string> warnings)
    {
        if (!PluginInstalled())
        {
            warnings.Add("The arborist herdr plugin is not linked, so the grove status pane was skipped. Link it with: herdr plugin link <arborist checkout>/integrations/herdr");
            return;
        }

        HerdrResult pane = Run(
            10000,
            "plugin", "pane", "open",
            "--plugin", "arborist",
            "--entrypoint", "status",
            "--placement", "split",
            "--target-pane", targetPane,
            "--direction", "right",
            "--env", $"ARB_GROVE_KEY={groveKey}",
            "--no-focus");
        if (pane.ExitCode != 0)
        {
            warnings.Add($"herdr status pane failed: {ErrorMessage(pane)}");
        }
    }

    private static string? FindWorkspace(string groveKey)
    {
        HerdrResult result = Run(5000, "workspace", "list");
        if (result.ExitCode != 0)
        {
            return null;
        }

        try
        {
            HerdrWorkspaceListResponse? response = JsonSerializer.Deserialize(
                result.StdOut,
                HerdrJsonContext.Default.HerdrWorkspaceListResponse);
            return response?.Result?.Workspaces?
                .FirstOrDefault(w => w.Label == groveKey)?
                .WorkspaceId;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>herdr prints one JSON document per response; a failed call carries
    /// error.message, and a missing binary or timeout gets a plain-language reason.</summary>
    private static string ErrorMessage(HerdrResult result)
        => result switch
        {
            { SpawnError: not null } => result.SpawnError,
            _ when result.StdOut.Contains("\"error\"")
                => TryReadError(result.StdOut) ?? $"herdr exited with code {result.ExitCode}."
                ,
            _ => FirstNonEmpty(result.StdErr, $"herdr exited with code {result.ExitCode}."),
        };

    private static string? TryReadError(string json)
    {
        try
        {
            HerdrErrorResponse? response = JsonSerializer.Deserialize(
                json,
                HerdrJsonContext.Default.HerdrErrorResponse);
            return response?.Error?.Message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ParsePaneId<T>(string json, JsonTypeInfo<T> type, Func<T, string?> select)
    {
        try
        {
            return select(JsonSerializer.Deserialize(json, type) ?? throw new JsonException());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string FirstNonEmpty(string first, string fallback)
        => string.IsNullOrWhiteSpace(first) ? fallback : first.Trim();

    private sealed record HerdrResult(int ExitCode, string StdOut, string StdErr, string? SpawnError);

    /// <summary>Runs the herdr CLI and captures its single JSON response. herdr responses are
    /// small, so reading both pipes before waiting cannot deadlock in practice.</summary>
    private static HerdrResult Run(int timeoutMs, params string[] args)
    {
        try
        {
            ProcessStartInfo startInfo = new("herdr")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("herdr could not be started");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill();
                return new HerdrResult(-1, stdout, stderr, "herdr timed out.");
            }

            return new HerdrResult(process.ExitCode, stdout, stderr, null);
        }
        catch (Exception e) when (e is not InvalidOperationException)
        {
            return new HerdrResult(-1, string.Empty, string.Empty, e.Message);
        }
    }
}

internal sealed class HerdrWorkspaceListResponse
{
    [JsonPropertyName("result")]
    public HerdrWorkspaceListResult? Result { get; set; }
}

internal sealed class HerdrWorkspaceListResult
{
    [JsonPropertyName("workspaces")]
    public List<HerdrWorkspaceInfo>? Workspaces { get; set; }
}

internal sealed class HerdrWorkspaceInfo
{
    [JsonPropertyName("workspace_id")]
    public string? WorkspaceId { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }
}

internal sealed class HerdrCreateResponse
{
    [JsonPropertyName("result")]
    public HerdrCreateResult? Result { get; set; }
}

internal sealed class HerdrCreateResult
{
    [JsonPropertyName("root_pane")]
    public HerdrPaneInfo? RootPane { get; set; }
}

internal sealed class HerdrSplitResponse
{
    [JsonPropertyName("result")]
    public HerdrSplitResult? Result { get; set; }
}

internal sealed class HerdrSplitResult
{
    [JsonPropertyName("pane")]
    public HerdrPaneInfo? Pane { get; set; }
}

internal sealed class HerdrPaneInfo
{
    [JsonPropertyName("pane_id")]
    public string? PaneId { get; set; }
}

internal sealed class HerdrPluginListResponse
{
    [JsonPropertyName("result")]
    public HerdrPluginListResult? Result { get; set; }
}

internal sealed class HerdrPluginListResult
{
    [JsonPropertyName("plugins")]
    public List<HerdrPluginInfo>? Plugins { get; set; }
}

internal sealed class HerdrPluginInfo
{
    [JsonPropertyName("plugin_id")]
    public string? PluginId { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }
}

internal sealed class HerdrErrorResponse
{
    [JsonPropertyName("error")]
    public HerdrError? Error { get; set; }
}

internal sealed class HerdrError
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

[JsonSerializable(typeof(HerdrWorkspaceListResponse))]
[JsonSerializable(typeof(HerdrCreateResponse))]
[JsonSerializable(typeof(HerdrSplitResponse))]
[JsonSerializable(typeof(HerdrPluginListResponse))]
[JsonSerializable(typeof(HerdrErrorResponse))]
internal partial class HerdrJsonContext : JsonSerializerContext;
