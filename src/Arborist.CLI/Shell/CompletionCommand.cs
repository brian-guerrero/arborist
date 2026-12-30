using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.State;

namespace Arborist.CLI.Shell;

/// <summary>The hidden command behind tab completion (AC-N5): one name per line, from the forest
/// state alone, so a Tab never waits on git or a provider.</summary>
internal static class CompletionCommand
{
    public static int Execute(CliOptions options, ArboristConfig config)
    {
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        IEnumerable<string> names = options.SubCommand switch
        {
            "groves" => document.Groves.Select(g => g.Name),
            "repos" when options.Positionals.ElementAtOrDefault(2) is { } grove
                => ForestPaths.Resolve(document, config, grove).Grove.Repos,
            _ => throw CommandLine.UsageError("Usage: arb __complete groves, or arb __complete repos <grove>."),
        };

        foreach (string name in names)
        {
            Console.Out.WriteLine(name);
        }

        return 0;
    }
}
