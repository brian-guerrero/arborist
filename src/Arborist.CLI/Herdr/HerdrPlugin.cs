using System.Text.Json;
using System.Text.Json.Serialization;

using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Forest;
using Arborist.CLI.Grove;
using Arborist.CLI.Navigation;
using Arborist.CLI.Open;
using Arborist.CLI.Output;
using Arborist.CLI.Prune;
using Arborist.CLI.State;
using Arborist.CLI.Sync;
using Arborist.CLI.Ui;

namespace Arborist.CLI.Herdr;

/// <summary>
/// `arb herdr &lt;entrypoint&gt;`: what the plugin manifest in integrations/herdr runs (AC-H1). Each
/// entrypoint is an ordinary arb command or view that takes its grove from the context herdr
/// passes in the environment. Not listed in the usage text, because only herdr calls it.
/// </summary>
internal static class HerdrPlugin
{
    private const string LinkPrefix = "arborist://grove/";

    public static int Execute(CliOptions options, ArboristConfig config)
        => options.SubCommand switch
        {
            "open" => Open(config),
            "worktree-created" => WorktreeCreated(config),
            "status" => InPane(() => ForGrove(options, config, key => StatusDashboard.Show(Command(["status", key], "--watch"), config))),
            "pick" => InPane(() => Pick(options, config)),
            "new" => InPane(() => New(config), wait: true),
            "sync" => InPane(() => ForGrove(options, config, key => SyncCommands.Sync(Command(["sync", key]), config)), wait: true),
            "rebase" => InPane(() => ForGrove(options, config, key => SyncCommands.Rebase(Command(["rebase", key]), config)), wait: true),
            "prune" => InPane(() => PruneCommands.Prune(Command(["prune"]), config), wait: true),
            _ => throw CommandLine.UsageError($"Unknown herdr entrypoint '{options.SubCommand}'."),
        };

    /// <summary>AC-H6: a grove key as a link that opens the grove, when a person reads it in a
    /// herdr pane; the plain key anywhere else.</summary>
    public static string Link(string key)
        => Environment.GetEnvironmentVariable("HERDR_ENV") == "1" && !Console.IsErrorRedirected
            ? $"\u001b]8;;{LinkPrefix}{key}\u001b\\{key}\u001b]8;;\u001b\\"
            : key;

    /// <summary>AC-H2/H6: opens the workspace of a clicked arborist://grove/&lt;key&gt; link, or of
    /// the grove the action was invoked in.</summary>
    private static int Open(ArboristConfig config)
        => OpenCommands.Execute(Command(["open", RequireContextGrove(config)], "--herdr"), config);

    /// <summary>AC-H7: a worktree made inside herdr registers its repository. A repository that is
    /// already registered is a no-op (AC-F4), so this runs for every worktree.</summary>
    private static int WorktreeCreated(ArboristConfig config)
    {
        string? repo = Read("HERDR_PLUGIN_EVENT_JSON", HerdrPluginJsonContext.Default.HerdrPluginEvent)
            ?.Data?.Workspace?.Worktree?.RepoRoot;
        return string.IsNullOrEmpty(repo) ? 0 : ForestAdd.Execute(Command(["forest", "add", repo]), config);
    }

    /// <summary>AC-H4: `arb go`'s picker, opening or focusing the chosen grove's workspace.</summary>
    private static int Pick(CliOptions options, ArboristConfig config)
        => PickGrove(options, config) is { } key ? OpenCommands.Execute(Command(["open", key], "--herdr"), config) : 0;

    /// <summary>AC-H2: `arb new` takes the key as an argument, so the pane asks for it first.</summary>
    private static int New(ArboristConfig config)
    {
        string? key = Ask("grove key (empty cancels): ");
        if (key is null)
        {
            return 0;
        }

        List<string> command = ["new", key];
        if (Ask("title (optional): ") is { } slug)
        {
            command.Add(slug);
        }

        return GroveCommands.New(Command(command), config);
    }

    /// <summary>Runs an action for the grove of this herdr context, or for a picked one.</summary>
    private static int ForGrove(CliOptions options, ArboristConfig config, Func<string, int> action)
        => (ContextGrove(config) ?? PickGrove(options, config)) is { } key ? action(key) : 0;

    private static string? PickGrove(CliOptions options, ArboristConfig config)
    {
        if (!ArbUi.CanPrompt(options))
        {
            throw NoGrove();
        }

        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        return GrovePicker.Show(document, document.Groves, string.Empty, options, config)?.Name;
    }

    private static string RequireContextGrove(ArboristConfig config)
        => ContextGrove(config) ?? throw NoGrove();

    private static ArbException NoGrove()
        => new("grove-not-found", "There is no grove in this herdr context.", "Use the grove picker, or run this from a grove's workspace.", 7);

    /// <summary>The grove herdr is pointing at: the clicked link, the key arb gave the pane, then
    /// the grove that contains the focused pane's or the workspace's directory (AC-N12).</summary>
    private static string? ContextGrove(ArboristConfig config)
    {
        HerdrPluginContext? context = Read("HERDR_PLUGIN_CONTEXT_JSON", HerdrPluginJsonContext.Default.HerdrPluginContext);
        string? url = Environment.GetEnvironmentVariable("HERDR_PLUGIN_CLICKED_URL") is { Length: > 0 } clicked ? clicked : context?.ClickedUrl;
        if (url?.StartsWith(LinkPrefix, StringComparison.Ordinal) == true)
        {
            return url[LinkPrefix.Length..];
        }

        if (Environment.GetEnvironmentVariable("ARB_GROVE_KEY") is { Length: > 0 } key)
        {
            return key;
        }

        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        return new[] { context?.FocusedPaneCwd, context?.WorkspaceCwd }
            .Where(directory => !string.IsNullOrEmpty(directory))
            .Select(directory => NavigationCommands.GroveAt(document, config, directory!))
            .FirstOrDefault(grove => grove is not null);
    }

    /// <summary>A pane closes with its command, so an error, or a result worth reading, waits for
    /// Enter first.</summary>
    private static int InPane(Func<int> command, bool wait = false)
    {
        int exitCode;
        try
        {
            exitCode = command();
        }
        catch (ArbException error) when (ArbUi.IsInteractive)
        {
            OutputWriter.WriteError(error, json: false);
            exitCode = error.ExitCode;
            wait = true;
        }

        if (wait && ArbUi.IsInteractive)
        {
            Ask("\npress Enter to close ");
        }

        return exitCode;
    }

    private static string? Ask(string prompt)
    {
        Console.Error.Write(prompt);
        return Console.In.ReadLine()?.Trim() is { Length: > 0 } answer ? answer : null;
    }

    private static CliOptions Command(List<string> positionals, params string[] flags)
        => new([.. flags], [], positionals);

    private static T? Read<T>(string variable, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        try
        {
            return Environment.GetEnvironmentVariable(variable) is { Length: > 0 } json
                ? JsonSerializer.Deserialize(json, type)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The part of herdr's PluginInvocationContext that arb reads.</summary>
internal sealed record HerdrPluginContext(
    [property: JsonPropertyName("clicked_url")] string? ClickedUrl,
    [property: JsonPropertyName("focused_pane_cwd")] string? FocusedPaneCwd,
    [property: JsonPropertyName("workspace_cwd")] string? WorkspaceCwd);

internal sealed record HerdrPluginEvent([property: JsonPropertyName("data")] HerdrPluginEventData? Data);

internal sealed record HerdrPluginEventData([property: JsonPropertyName("workspace")] HerdrEventWorkspace? Workspace);

internal sealed record HerdrEventWorkspace([property: JsonPropertyName("worktree")] HerdrEventWorktree? Worktree);

internal sealed record HerdrEventWorktree([property: JsonPropertyName("repo_root")] string? RepoRoot);

[JsonSerializable(typeof(HerdrPluginContext))]
[JsonSerializable(typeof(HerdrPluginEvent))]
internal partial class HerdrPluginJsonContext : JsonSerializerContext;
