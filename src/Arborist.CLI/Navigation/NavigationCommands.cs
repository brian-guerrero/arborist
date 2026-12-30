using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Navigation;

internal static class NavigationCommands
{
    public static int Path(CliOptions options, ArboristConfig config)
    {
        string? input = options.Positionals.ElementAtOrDefault(1);
        string? repo = options.Positionals.ElementAtOrDefault(2);

        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        // A missing grove opens the picker on a TTY (AC-N2), including through the shell
        // wrapper's `cd`, whose command substitution captures stdout; the view then renders
        // on stderr and the one path still goes to stdout (AC-N1).
        GroveResolution resolution = ResolveWithPicker(document, config, input, options);
        string path = repo is not null
            ? ForestPaths.TreePath(
                document,
                config,
                resolution.Grove,
                ForestPaths.ResolveRepo(resolution.Grove, repo))
            : resolution.RepoName is not null
                ? ForestPaths.TreePath(document, config, resolution.Grove, resolution.RepoName)
                : ForestPaths.GrovePath(document, config, resolution.Grove);

        path = System.IO.Path.GetFullPath(path);
        WritePathResult(options, path);
        return 0;
    }

    public static int Go(CliOptions options, ArboristConfig config)
    {
        string? input = options.Positionals.ElementAtOrDefault(1);

        using StateStore store = StateStore.OpenForWrite();
        ForestDocument document = store.Load();
        string? currentGrove = CurrentGrove(document, config);

        string? current = document.Current ?? currentGrove;
        GroveResolution resolution;
        if (input == "-")
        {
            string? previous = document.Previous
                ?? throw new ArbException(
                    "grove-not-found",
                    "There is no previously used grove.",
                    "Run arb go <grove> first, then arb go -.",
                    7);
            resolution = ForestPaths.Resolve(document, config, previous);
            document.Previous = current ?? resolution.Grove.Name;
        }
        else
        {
            resolution = ResolveWithPicker(document, config, input, options);
            document.Previous = string.Equals(current, resolution.Grove.Name, StringComparison.Ordinal)
                ? document.Previous ?? resolution.Grove.Name
                : current ?? resolution.Grove.Name;
        }

        document.Current = resolution.Grove.Name;

        string path = System.IO.Path.GetFullPath(
            resolution.RepoName is null
                ? ForestPaths.GrovePath(document, config, resolution.Grove)
                : ForestPaths.TreePath(document, config, resolution.Grove, resolution.RepoName));
        store.Save(document);

        WritePathResult(options, path);

        return 0;
    }

    /// <summary>
    /// Prints the resolved path (AC-N1): exactly one absolute directory on stdout — or, when
    /// the shell wrapper passes ARB_RESULT_FILE, into that file instead. The wrapper keeps the
    /// terminal attached to the process so the interactive picker (AC-N2) renders normally,
    /// and reads the result from the file to cd.
    /// </summary>
    private static void WritePathResult(CliOptions options, string path)
    {
        string? resultFile = Environment.GetEnvironmentVariable("ARB_RESULT_FILE");
        if (!string.IsNullOrEmpty(resultFile))
        {
            File.WriteAllText(resultFile, path + "\n");
            return;
        }

        if (options.Json)
        {
            OutputWriter.WriteJson(new PathResult { Path = path }, ArboristJsonContext.Default.PathResult);
        }
        else
        {
            Console.Out.WriteLine(path);
        }
    }

    public static GroveResolution ResolveWithPicker(
        ForestDocument document,
        ArboristConfig config,
        string? input,
        CliOptions options)
    {
        if (input is null)
        {
            if (!CanUsePicker(options))
            {
                throw CommandLine.UsageError("Missing <grove>. Pass a grove key, or run on a TTY to open the picker.");
            }

            return new GroveResolution(PickGrove(document, document.Groves, config, options, string.Empty));
        }

        try
        {
            return ForestPaths.Resolve(document, config, input);
        }
        catch (ArbException e) when (e.Code == "ambiguous-match" && CanUsePicker(options))
        {
            return new GroveResolution(PickGrove(document, document.Groves, config, options, input));
        }
    }

    public static string? CurrentGrove(ForestDocument document, ArboristConfig config)
        => GroveAt(document, config, Directory.GetCurrentDirectory());

    /// <summary>The grove whose folder contains a directory (AC-N12), or null.</summary>
    public static string? GroveAt(ForestDocument document, ArboristConfig config, string directory)
    {
        try
        {
            return ForestPaths.Resolve(document, config, directory).Grove.Name;
        }
        catch (ArbException)
        {
            return null;
        }
    }

    private static bool CanUsePicker(CliOptions options)
        => Ui.ArbUi.CanPrompt(options);

    private static GroveEntry PickGrove(ForestDocument document, List<GroveEntry> groves, ArboristConfig config, CliOptions options, string filter)
    {
        GroveEntry? picked = Ui.GrovePicker.Show(document, groves, filter, options, config);
        return picked
            ?? throw CommandLine.UsageError("Grove selection was cancelled.");
    }
}
