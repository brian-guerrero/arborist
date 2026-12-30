using Arborist.CLI.Errors;

namespace Arborist.CLI.Cli;

internal sealed class CliOptions
{
    private readonly HashSet<string> _flags;
    private readonly Dictionary<string, string> _values;

    public CliOptions(HashSet<string> flags, Dictionary<string, string> values, List<string> positionals)
    {
        _flags = flags;
        _values = values;
        Positionals = positionals;
    }

    public List<string> Positionals { get; }

    /// <summary>Everything after `arb x &lt;extension&gt; &lt;command&gt;`, exactly as typed.</summary>
    public string[] ExtensionArguments { get; init; } = [];

    public string? Command => Positionals.Count > 0 ? Positionals[0] : null;

    public string? SubCommand => Positionals.Count > 1 ? Positionals[1] : null;

    public bool Has(string flag) => _flags.Contains(flag);

    public bool Json => Has("--json");

    public bool Quiet => Has("--quiet");

    public bool Verbose => Has("--verbose");

    public bool DryRun => Has("--dry-run");

    public string? Value(string option) => _values.GetValueOrDefault(option);

    public string RequireValue(string option)
    {
        string? value = Value(option);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw CommandLine.UsageError($"Option '{option}' requires a value.");
        }

        return value;
    }
}

internal static class CommandLine
{
    public const string Usage = """
        usage: arb <command> [options]

        forest:
          arb forest add <path|url> [--name <name>] [--provider <github|gitlab|azure|none>]
          arb forest list
          arb forest remove <repo>
          arb forest rebuild

        groves:
          arb init [bash|zsh|fish|pwsh] [--yes] [--root <dir>]
          arb new <key> [slug] [--repos <a,b>] [--from <branch>]
          arb grove add|remove <grove> <repo>
          arb grove meta get|set <grove> <name> [value]
          arb grove retitle <grove> <slug>

        daily:
          arb status [grove] [--offline] [--watch] [--json]
          arb path <grove> [repo]
          arb go [grove]
          arb open [grove] [--ide <ide>] [--herdr]
          arb sync [grove] [--merge] [--rebase]
          arb rebase [grove] [--continue] [--abort]
          arb prune [--apply] [--keep-branch] [--older-than <days>] [--force-local-commits]
          arb undo
          arb prompt
          arb doctor
          arb skill install|update|uninstall [--project]

        extensions:
          arb ext install <path|git-url> [--yes]
          arb ext link <path>
          arb ext list
          arb ext enable|disable|remove|trust <extension>
          arb x <extension> <command> [--grove <key>] [args...]

        global options: --json, --quiet, --no-color, --verbose, --dry-run
        """;

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "--name", "--provider", "--repos", "--from", "--root", "--ide", "--older-than", "--summarize-cmd", "--grove",
    };

    private static readonly HashSet<string> SwitchOptions = new(StringComparer.Ordinal)
    {
        "--json", "--quiet", "--no-color", "--verbose", "--dry-run", "--help", "--demo", "--yes",
        "--offline", "--watch", "--apply", "--keep-branch", "--force", "--force-local-commits",
        "--no-mouse", "--herdr", "--continue", "--abort", "--merge", "--rebase", "--project",
    };

    public static CliOptions Parse(string[] args)
    {
        HashSet<string> flags = new(StringComparer.Ordinal);
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        List<string> positionals = [];
        string[] extensionArguments = [];

        for (int i = 0; i < args.Length; i++)
        {
            if (positionals.Count == 3 && positionals[0] == "x")
            {
                // The rest belongs to the extension's command, including options arb knows.
                extensionArguments = args[i..];
                break;
            }

            string arg = args[i];
            if (arg == "-h" || arg == "-")
            {
                if (arg == "-h")
                {
                    flags.Add("--help");
                }
                else
                {
                    positionals.Add(arg);
                }

                continue;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positionals.Add(arg);
                continue;
            }

            string key = arg;
            string? inlineValue = null;
            int equals = arg.IndexOf('=');
            if (equals >= 0)
            {
                key = arg[..equals];
                inlineValue = arg[(equals + 1)..];
            }

            if (SwitchOptions.Contains(key))
            {
                if (inlineValue is not null)
                {
                    throw UsageError($"Option '{key}' does not take a value.");
                }

                flags.Add(key);
            }
            else if (ValueOptions.Contains(key))
            {
                string value = inlineValue ?? NextValue(args, ref i, key);
                values[key] = value;
            }
            else
            {
                throw UsageError($"Unknown option '{arg}'.");
            }
        }

        return new CliOptions(flags, values, positionals) { ExtensionArguments = extensionArguments };
    }

    public static ArbException UsageError(string message)
        => new("bad-usage", message, Usage, 2);

    private static string NextValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw UsageError($"Option '{option}' requires a value.");
        }

        index++;
        return args[index];
    }
}
