using System.Text.Json.Serialization;
using Arborist.CLI.State;
using Tomlyn;
using Tomlyn.Serialization;

namespace Arborist.CLI.Config;

internal sealed class ArboristConfig
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("forest")]
    public ForestConfig Forest { get; set; } = new();

    [JsonPropertyName("groves")]
    public GrovesConfig Groves { get; set; } = new();

    [JsonPropertyName("open")]
    public OpenConfig Open { get; set; } = new();

    [JsonPropertyName("ui")]
    public UiConfig Ui { get; set; } = new();

    [JsonPropertyName("herdr")]
    public HerdrConfig Herdr { get; set; } = new();
}

internal sealed class ForestConfig
{
    [JsonPropertyName("root")]
    public string? Root { get; set; }
}

internal sealed class GrovesConfig
{
    [JsonPropertyName("folder_slug")]
    public bool FolderSlug { get; set; }

    [JsonPropertyName("branch_pattern")]
    public string BranchPattern { get; set; } = "{key}";

    [JsonPropertyName("stale_days")]
    public int StaleDays { get; set; } = 30;
}

internal sealed class OpenConfig
{
    [JsonPropertyName("ide")]
    public string? Ide { get; set; }
}

internal sealed class UiConfig
{
    [JsonPropertyName("mouse")]
    public bool Mouse { get; set; } = true;
}

internal sealed class HerdrConfig
{
    [JsonPropertyName("enabled")]
    public string Enabled { get; set; } = "auto";

    [JsonPropertyName("status_pane")]
    public bool StatusPane { get; set; } = true;

    [JsonPropertyName("picker_pane")]
    public bool PickerPane { get; set; } = true;
}

[TomlSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[TomlSerializable(typeof(ArboristConfig))]
internal partial class ArboristConfigContext : TomlSerializerContext;

internal static class ConfigStore
{
    public static string ConfigPath => Path.Combine(StateStore.ResolveHome(), "config.toml");

    public static ArboristConfig Load()
    {
        string path = ConfigPath;
        if (!File.Exists(path))
        {
            return new ArboristConfig();
        }

        try
        {
            string text = File.ReadAllText(path);
            return TomlSerializer.Deserialize(text, ArboristConfigContext.Default.ArboristConfig)
                ?? new ArboristConfig();
        }
        catch (Exception e) when (e is Tomlyn.TomlException or FormatException)
        {
            throw new Errors.ArbException(
                "invalid-config",
                $"{path} is not valid TOML.",
                $"Fix {path}, then run arb again.",
                1);
        }
    }

    public static void SetForestRoot(string root)
    {
        string path = ConfigPath;
        Directory.CreateDirectory(StateStore.ResolveHome());
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(StateStore.ExpandHome(root)));
        string escaped = normalized.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        string line = $"root = \"{escaped}\"";

        if (!File.Exists(path))
        {
            File.WriteAllText(path, $"schema_version = 1\n\n[forest]\n{line}\n");
            return;
        }

        string text = File.ReadAllText(path);
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        bool inForest = false;
        bool replaced = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith('['))
            {
                inForest = trimmed.Equals("[forest]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inForest && (trimmed.StartsWith("root", StringComparison.OrdinalIgnoreCase)))
            {
                lines[i] = line;
                replaced = true;
                break;
            }
        }

        if (replaced)
        {
            File.WriteAllText(path, string.Join('\n', lines));
            return;
        }

        string suffix = text.EndsWith('\n') ? string.Empty : "\n";
        File.WriteAllText(path, $"{text}{suffix}\n[forest]\n{line}\n");
    }

    public static void SetIde(string ide)
    {
        string path = ConfigPath;
        Directory.CreateDirectory(StateStore.ResolveHome());
        string text = File.Exists(path) ? File.ReadAllText(path) : "schema_version = 1\n";
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        bool inOpen = false;
        bool replaced = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith('['))
            {
                inOpen = trimmed.Equals("[open]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inOpen && trimmed.StartsWith("ide", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"ide = \"{ide}\"";
                replaced = true;
                break;
            }
        }

        if (replaced)
        {
            File.WriteAllText(path, string.Join('\n', lines));
        }
        else
        {
            string suffix = text.EndsWith('\n') ? string.Empty : "\n";
            File.WriteAllText(path, $"{text}{suffix}\n[open]\nide = \"{ide}\"\n");
        }
    }

    public static string ForestRoot(ArboristConfig config)
    {
        string root = string.IsNullOrWhiteSpace(config.Forest.Root)
            ? Path.Combine(StateStore.ExpandHome("~"), "forest")
            : StateStore.ExpandHome(config.Forest.Root);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }
}
