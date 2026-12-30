using System.Text.Json.Serialization;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Extensions;

internal sealed class ExtListItem
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("source")]
    public string Source { get; init; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; }

    [JsonPropertyName("trust")]
    public string Trust { get; init; } = string.Empty;

    [JsonPropertyName("needsArbVersion")]
    public string? NeedsArbVersion { get; init; }
}

internal sealed class ExtListResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("extensions")]
    public List<ExtListItem> Extensions { get; init; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

internal static class ExtensionCommands
{
    public static int Install(CliOptions options, ArboristConfig config)
    {
        string input = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <path|git-url> for arb ext install.");
        string source = Path.GetFullPath(input);
        string workFolder = source;

        if (Directory.Exists(source))
        {
            // Local folder.
        }
        else if (source.EndsWith(".git", StringComparison.OrdinalIgnoreCase) || input.Contains("://", StringComparison.Ordinal) || input.StartsWith("git@", StringComparison.Ordinal))
        {
            string temp = Path.Combine(Path.GetTempPath(), $"arb-ext-{Guid.NewGuid():N}");
            Git.GitCli.RunNetwork(60000, null, "clone", "--depth", "1", input, temp);
            workFolder = temp;
        }
        else
        {
            throw new ArbException(
                "ext-not-found",
                $"'{input}' is neither an existing folder nor a git URL.",
                "Point arb ext install at a local folder or a git URL.",
                7);
        }

        ExtensionManifest manifest = ExtensionManifestStore.Load(workFolder);
        List<ExtensionRecord> registry = ExtensionRegistry.Load();
        ExtensionRecord? existing = registry.FirstOrDefault(r => string.Equals(r.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));

        // AC-X1: show the manifest's hooks and commands, and require confirmation unless --yes.
        OutputWriter.WriteMessage($"Installing {manifest.Id} {manifest.Version} ({manifest.Name})", options.Quiet);
        OutputWriter.WriteMessage("Hooks:", options.Quiet);
        foreach (ExtensionHook hook in manifest.Hooks)
        {
            OutputWriter.WriteMessage($"  {hook.On} -> {string.Join(' ', hook.Run)}", options.Quiet);
        }

        OutputWriter.WriteMessage("Commands:", options.Quiet);
        foreach (ExtensionCommandSpec command in manifest.Commands)
        {
            OutputWriter.WriteMessage($"  {command.Name}: {command.Title}", options.Quiet);
        }

        if (!options.Has("--yes"))
        {
            if (Console.IsInputRedirected)
            {
                throw CommandLine.UsageError("arb ext install needs --yes when stdin is not a terminal.");
            }

            Console.Error.Write("Install this extension? [y/N] ");
            if (!string.Equals(Console.In.ReadLine(), "y", StringComparison.OrdinalIgnoreCase))
            {
                OutputWriter.WriteMessage("Install cancelled.", options.Quiet);
                return 0;
            }
        }

        // Forest-folder extensions stay untrusted until `arb ext trust` (AC-X8).
        bool fromForest = ForestPaths.IsUnder(workFolder, ConfigStore.ForestRoot(config), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        string installedPath = ExtensionRegistry.CopyIntoManagedRoot(manifest, workFolder);
        if (workFolder != source && Directory.Exists(workFolder))
        {
            Directory.Delete(workFolder, recursive: true);
        }

        ExtensionRecord record = new()
        {
            Id = manifest.Id,
            Name = manifest.Name,
            Version = manifest.Version,
            Source = input,
            Path = installedPath,
            Enabled = true,
            TrustedHash = fromForest ? null : ExtensionManifestStore.ContentHash(installedPath),
        };

        if (existing is null)
        {
            registry.Add(record);
        }
        else
        {
            // Re-install keeps the trust decision only when the content is unchanged.
            string? previousTrust = existing.TrustedHash;
            bool trustedStill = previousTrust is not null
                && string.Equals(previousTrust, record.TrustedHash, StringComparison.Ordinal);
            int index = registry.IndexOf(existing);
            record.TrustedHash = trustedStill ? previousTrust : record.TrustedHash;
            registry[index] = record;
        }

        ExtensionRegistry.Save(registry);
        WriteSimple(options, $"Installed extension {manifest.Id} {manifest.Version} at {installedPath}.");
        return 0;
    }

    public static int Link(CliOptions options, ArboristConfig config)
    {
        string input = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <path> for arb ext link.");
        string folder = Path.GetFullPath(input);
        if (!Directory.Exists(folder))
        {
            throw new ArbException("ext-not-found", $"'{folder}' is not a folder.", "Point arb ext link at an extension folder.", 7);
        }

        ExtensionManifest manifest = ExtensionManifestStore.Load(folder);
        List<ExtensionRecord> registry = ExtensionRegistry.Load();
        ExtensionRecord record = new()
        {
            Id = manifest.Id,
            Name = manifest.Name,
            Version = manifest.Version,
            Source = folder,
            Path = folder,
            Enabled = true,
            TrustedHash = null, // Linked folders always need an explicit trust (AC-X8).
        };

        int index = registry.FindIndex(r => string.Equals(r.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            registry.Add(record);
        }
        else
        {
            registry[index] = record;
        }

        ExtensionRegistry.Save(registry);
        WriteSimple(options, $"Linked extension {manifest.Id} {manifest.Version} at {folder}. Run arb ext trust {manifest.Id} to allow its hooks.");
        return 0;
    }

    public static int List(CliOptions options, ArboristConfig config)
    {
        List<string> warnings = [];
        List<ExtensionRecord> registry = ExtensionRegistry.Load();
        List<ExtListItem> items = registry.Select(record =>
        {
            ExtensionManifest? manifest = null;
            try
            {
                if (Directory.Exists(record.Path))
                {
                    manifest = ExtensionManifestStore.Load(record.Path);
                }
            }
            catch (ArbException)
            {
            }

            return new ExtListItem
            {
                Id = record.Id,
                Name = record.Name,
                Version = record.Version,
                Source = record.Source,
                Enabled = record.Enabled,
                Trust = ExtensionRegistry.TrustState(record),
                NeedsArbVersion = manifest?.MinArbVersion,
            };
        }).ToList();

        // AC-X10: doctor-grade warnings ride along with the list.
        foreach (ExtListItem item in items)
        {
            if (item.NeedsArbVersion is { } minimum && VersionComparison.Parse(minimum) > VersionComparison.Parse(Agents.AgentsCommands.Version))
            {
                warnings.Add($"Extension '{item.Id}' needs arb {minimum}; this is {Agents.AgentsCommands.Version}.");
            }

            if (item.Trust is "untrusted" or "changed")
            {
                warnings.Add($"Extension '{item.Id}' is {item.Trust}; run arb ext trust {item.Id} to allow its hooks.");
            }
        }

        if (options.Json)
        {
            OutputWriter.WriteJson(new ExtListResult { Extensions = items, Warnings = warnings }, ExtensionJsonContext.Default.ExtListResult);
        }
        else
        {
            foreach (ExtListItem item in items)
            {
                OutputWriter.WriteMessage($"{item.Id,-20} {item.Version,-8} {(item.Enabled ? "enabled " : "disabled")} {item.Trust,-10} {item.Source}", options.Quiet);
            }

            foreach (string warning in warnings)
            {
                OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
            }

            if (items.Count == 0)
            {
                OutputWriter.WriteMessage("No extensions installed.", options.Quiet);
            }
        }

        return 0;
    }

    public static int Enable(CliOptions options, ArboristConfig config) => Toggle(options, enabled: true);

    public static int Disable(CliOptions options, ArboristConfig config) => Toggle(options, enabled: false);

    public static int Remove(CliOptions options, ArboristConfig config)
    {
        string id = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <extension> for arb ext remove.");
        List<ExtensionRecord> registry = ExtensionRegistry.Load();
        ExtensionRecord record = ExtensionRegistry.Find(registry, id);
        registry.Remove(record);
        ExtensionRegistry.Save(registry);

        // Only delete folders arb copied; linked and forest folders belong to the user.
        string managedRoot = Path.Combine(StateStore.ResolveHome(), "extensions");
        if (ForestPaths.IsUnder(record.Path, managedRoot, StringComparison.Ordinal) && Directory.Exists(record.Path))
        {
            Directory.Delete(record.Path, recursive: true);
        }

        WriteSimple(options, $"Removed extension {record.Id}.");
        return 0;
    }

    public static int Trust(CliOptions options, ArboristConfig config)
    {
        string id = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError("Missing <extension> for arb ext trust.");
        List<ExtensionRecord> registry = ExtensionRegistry.Load();
        ExtensionRecord record = ExtensionRegistry.Find(registry, id);
        if (!Directory.Exists(record.Path))
        {
            throw new ArbException("ext-not-found", $"Extension '{record.Id}' is missing at {record.Path}.", "Re-install it with arb ext install.", 7);
        }

        string hash = ExtensionManifestStore.ContentHash(record.Path);
        record.TrustedHash = hash;
        ExtensionRegistry.Save(registry);
        WriteSimple(options, $"Trusted extension {record.Id} ({hash[..12]}).");
        return 0;
    }

    /// <summary>
    /// AC-X6: runs an extension command from any directory, with the grove from --grove or the cwd.
    /// The command gets every argument after its name, owns stdio, and sets arb's exit code. arb's
    /// own options go before the command name; only --grove is also read after it.
    /// </summary>
    public static int Run(CliOptions options, ArboristConfig config)
    {
        string extensionId = options.Positionals.ElementAtOrDefault(1)
            ?? throw CommandLine.UsageError("Missing <extension> for arb x.");
        string commandName = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError($"Missing <command> for arb x {extensionId}.");

        List<string> warnings = [];
        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        List<(ExtensionRecord Record, ExtensionManifest Manifest)> runnable =
            ExtensionRegistry.Runnable(ExtensionRegistry.Load(), config, warnings);
        (ExtensionRecord Record, ExtensionManifest Manifest) entry = default;
        bool found = false;
        foreach ((ExtensionRecord Record, ExtensionManifest Manifest) candidate in runnable)
        {
            if (string.Equals(candidate.Record.Id, extensionId, StringComparison.OrdinalIgnoreCase))
            {
                entry = candidate;
                found = true;
                break;
            }
        }

        if (!found)
        {
            throw new ArbException(
                "ext-not-found",
                $"Extension '{extensionId}' is not installed, enabled, and trusted.",
                $"Run arb ext list, then arb ext trust {extensionId} if needed.",
                7);
        }

        ExtensionCommandSpec command = entry.Manifest!.Commands
                .FirstOrDefault(c => string.Equals(c.Name, commandName, StringComparison.Ordinal))
            ?? throw new ArbException(
                "ext-not-found",
                $"Extension '{extensionId}' has no command '{commandName}'.",
                "Run arb ext list to see its commands.",
                7);

        string? groveInput = options.Value("--grove") ?? GroveArgument(options.ExtensionArguments);
        GroveEntry? grove = null;
        if (groveInput is not null)
        {
            grove = Navigation.NavigationCommands.ResolveWithPicker(document, config, groveInput, options).Grove;
        }
        else
        {
            string? current = Navigation.NavigationCommands.CurrentGrove(document, config);
            if (current is not null)
            {
                grove = document.Groves.First(g => string.Equals(g.Name, current, StringComparison.Ordinal));
            }
        }

        foreach (string warning in warnings)
        {
            OutputWriter.WriteMessage($"warning: {warning}", options.Quiet);
        }

        return ExtensionRunner.RunCommand(
            entry.Record!,
            command,
            options.ExtensionArguments,
            new ExtensionContext { Event = $"command.{commandName}", Document = document, Config = config, Grove = grove });
    }

    /// <summary>The --grove value among an extension command's arguments, which still reach the
    /// command unchanged; after a "--" they are the command's alone.</summary>
    private static string? GroveArgument(string[] arguments)
    {
        const string Option = "--grove";
        for (int i = 0; i < arguments.Length && arguments[i] != "--"; i++)
        {
            if (arguments[i].StartsWith(Option + "=", StringComparison.Ordinal))
            {
                return arguments[i][(Option.Length + 1)..];
            }

            if (arguments[i] == Option)
            {
                return arguments.ElementAtOrDefault(i + 1);
            }
        }

        return null;
    }

    private static int Toggle(CliOptions options, bool enabled)
    {
        string id = options.Positionals.ElementAtOrDefault(2)
            ?? throw CommandLine.UsageError($"Missing <extension> for arb ext {(enabled ? "enable" : "disable")}.");
        List<ExtensionRecord> registry = ExtensionRegistry.Load();
        ExtensionRecord record = ExtensionRegistry.Find(registry, id);
        record.Enabled = enabled;
        ExtensionRegistry.Save(registry);
        WriteSimple(options, $"{(enabled ? "Enabled" : "Disabled")} extension {record.Id}.");
        return 0;
    }

    private static void WriteSimple(CliOptions options, string message)
    {
        if (options.Json)
        {
            OutputWriter.WriteJson(
                new SimpleResult { Message = message, Warnings = [] },
                ArboristJsonContext.Default.SimpleResult);
        }
        else
        {
            OutputWriter.WriteMessage(message, options.Quiet);
        }
    }
}
