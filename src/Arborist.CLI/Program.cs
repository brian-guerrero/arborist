using Arborist.CLI.Agents;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Extensions;
using Arborist.CLI.Errors;
using Arborist.CLI.Forest;
using Arborist.CLI.Grove;
using Arborist.CLI.Navigation;
using Arborist.CLI.Open;
using Arborist.CLI.Output;
using Arborist.CLI.Prune;
using Arborist.CLI.Shell;
using Arborist.CLI.Status;
using Arborist.CLI.Sync;
using Arborist.CLI.Ui;

bool json = args.Contains("--json", StringComparer.Ordinal);
bool verbose = args.Contains("--verbose", StringComparer.Ordinal);

try
{
    CliOptions options = CommandLine.Parse(args);

    if (options.Has("--help"))
    {
        Console.Out.WriteLine(CommandLine.Usage);
        return 0;
    }

    if (options.Has("--demo"))
    {
        Demo.Run();
        return 0;
    }

    ArboristConfig config = ConfigStore.Load();

    // With no arguments on a TTY, arb opens the interactive status view.
    if (options.Command is null && ArbUi.IsInteractive && !options.Json)
    {
        return StatusDashboard.Show(options, config);
    }

    return (options.Command, options.SubCommand) switch
    {
        ("forest", "add") => ForestAdd.Execute(options, config),
        ("forest", "list") => ForestCommands.List(options, config),
        ("forest", "remove") => ForestCommands.Remove(options, config),
        ("forest", "rebuild") => ForestCommands.Rebuild(options, config),
        ("init", _) => InitCommand.Execute(options, config),
        ("new", _) => GroveCommands.New(options, config),
        ("grove", "add") => GroveCommands.AddRepo(options, config),
        ("grove", "remove") => GroveCommands.RemoveRepo(options, config),
        ("grove", "meta") => GroveCommands.Meta(options, config),
        ("grove", "retitle") => GroveCommands.Retitle(options, config),
        ("status", _) => StatusCommands.Show(options, config),
        ("prompt", _) => StatusCommands.Prompt(options, config),
        ("path", _) => NavigationCommands.Path(options, config),
        ("go", _) => NavigationCommands.Go(options, config),
        ("open", _) => OpenCommands.Execute(options, config),
        ("sync", _) => SyncCommands.Sync(options, config),
        ("rebase", _) => SyncCommands.Rebase(options, config),
        ("prune", _) => PruneCommands.Prune(options, config),
        ("undo", _) => PruneCommands.Undo(options, config),
        ("doctor", _) => AgentsCommands.Doctor(options, config),
        ("skill", _) => AgentsCommands.Skill(options),
        ("ext", "install") => ExtensionCommands.Install(options, config),
        ("ext", "link") => ExtensionCommands.Link(options, config),
        ("ext", "list") => ExtensionCommands.List(options, config),
        ("ext", "enable") => ExtensionCommands.Enable(options, config),
        ("ext", "disable") => ExtensionCommands.Disable(options, config),
        ("ext", "remove") => ExtensionCommands.Remove(options, config),
        ("ext", "trust") => ExtensionCommands.Trust(options, config),
        ("x", _) => ExtensionCommands.Run(options, config),
        ("__complete", _) => CompletionCommand.Execute(options, config),
        _ => throw UnknownCommand(options),
    };
}
catch (Exception wrapped) when (ArbException.From(wrapped) is { } error)
{
    OutputWriter.WriteError(error, json);
    return error.ExitCode;
}
catch (Exception error) when (verbose)
{
    OutputWriter.WriteError(
        new ArbException("internal", error.Message, "Run arb without --verbose for a short message.", 1),
        json);
    Console.Error.WriteLine(error);
    return 1;
}
catch (Exception)
{
    OutputWriter.WriteError(
        new ArbException("internal", "An unexpected error occurred.", "Run arb --verbose for details.", 1),
        json);
    return 1;
}

static ArbException UnknownCommand(CliOptions options)
{
    string command = string.Join(' ', new[] { options.Command, options.SubCommand }.Where(x => x is not null));
    return CommandLine.UsageError($"Unknown command '{command}'.");
}
