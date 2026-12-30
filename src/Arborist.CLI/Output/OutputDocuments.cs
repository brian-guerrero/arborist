using System.Text.Json.Serialization;
using Arborist.CLI.State;

namespace Arborist.CLI.Output;

internal sealed class AddResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("added")]
    public bool Added { get; init; }

    [JsonPropertyName("repo")]
    public RepoEntry Repo { get; init; } = new();

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

internal sealed class ForestListResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("root")]
    public string Root { get; init; } = string.Empty;

    [JsonPropertyName("repos")]
    public List<RepoEntry> Repos { get; init; } = [];
}

internal sealed class StatusResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("forest")]
    public string Forest { get; init; } = string.Empty;

    [JsonPropertyName("groves")]
    public List<GroveStatus> Groves { get; init; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

internal sealed class GroveStatus
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("slug")]
    public string? Slug { get; init; }

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; init; } = "active";

    [JsonPropertyName("trees")]
    public List<TreeStatus> Trees { get; init; } = [];
}

internal sealed class TreeStatus
{
    [JsonPropertyName("repo")]
    public string Repo { get; init; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("branch")]
    public string Branch { get; init; } = string.Empty;

    [JsonPropertyName("ahead")]
    public int Ahead { get; init; }

    [JsonPropertyName("behind")]
    public int Behind { get; init; }

    [JsonPropertyName("dirtyFiles")]
    public int DirtyFiles { get; init; }

    [JsonPropertyName("pr")]
    public PrInfo? Pr { get; set; }

    [JsonPropertyName("pruneCandidate")]
    public PruneCandidateInfo? PruneCandidate { get; init; }

    /// <summary>Why git could not report on the tree in time; its branch and counts are unknown
    /// then. Null otherwise.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("state")]
    public string State { get; init; } = "active";
}

internal sealed class PrInfo
{
    [JsonPropertyName("provider")]
    public string Provider { get; init; } = string.Empty;

    [JsonPropertyName("number")]
    public int Number { get; init; }

    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;
}

internal sealed class PruneCandidateInfo
{
    [JsonPropertyName("reason")]
    public string Reason { get; init; } = string.Empty;

    [JsonPropertyName("safe")]
    public bool Safe { get; init; }
}

internal sealed class PathResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;
}

internal sealed class MetaResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; init; } = string.Empty;
}

internal sealed class InitResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("directory")]
    public string Directory { get; init; } = string.Empty;

    [JsonPropertyName("found")]
    public List<RepoEntry> Found { get; init; } = [];

    [JsonPropertyName("registered")]
    public List<RepoEntry> Registered { get; init; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

internal sealed class SimpleResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("ok")]
    public bool Ok { get; init; } = true;

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

internal sealed class ErrorResult
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion => 1;

    [JsonPropertyName("error")]
    public ErrorBody Error { get; init; } = new();
}

internal sealed class ErrorBody
{
    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("hint")]
    public string Hint { get; init; } = string.Empty;
}
