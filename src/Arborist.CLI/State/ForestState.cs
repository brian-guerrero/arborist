using System.Text.Json.Serialization;

namespace Arborist.CLI.State;

internal sealed class ForestDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("root")]
    public string Root { get; set; } = string.Empty;

    [JsonPropertyName("repos")]
    public List<RepoEntry> Repos { get; set; } = [];

    [JsonPropertyName("groves")]
    public List<GroveEntry> Groves { get; set; } = [];

    [JsonPropertyName("current")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Current { get; set; }

    [JsonPropertyName("previous")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Previous { get; set; }
}

internal sealed class RepoEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; set; }

    [JsonPropertyName("remote")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Remote { get; set; }

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "none";

    [JsonPropertyName("defaultBranch")]
    public string DefaultBranch { get; set; } = string.Empty;
}

internal sealed class GroveEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("slug")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Slug { get; set; }

    [JsonPropertyName("created")]
    public string Created { get; set; } = string.Empty;

    [JsonPropertyName("repos")]
    public List<string> Repos { get; set; } = [];
}
