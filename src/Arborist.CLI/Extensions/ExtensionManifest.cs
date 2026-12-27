using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Arborist.CLI.Errors;
using Tomlyn;
using Tomlyn.Serialization;

namespace Arborist.CLI.Extensions;

/// <summary>An external program declared in arborist-extension.toml (AC-X2).</summary>
internal sealed class ExtensionManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "0.1.0";

    [JsonPropertyName("min_arb_version")]
    public string? MinArbVersion { get; set; }

    [JsonPropertyName("hooks")]
    public List<ExtensionHook> Hooks { get; set; } = [];

    [JsonPropertyName("commands")]
    public List<ExtensionCommandSpec> Commands { get; set; } = [];
}

/// <summary>A hook: run on a lifecycle event. `run` is an argv array, never a shell string.</summary>
internal sealed class ExtensionHook
{
    [JsonPropertyName("on")]
    public string On { get; set; } = string.Empty;

    [JsonPropertyName("run")]
    public List<string> Run { get; set; } = [];

    [JsonPropertyName("timeout_seconds")]
    public int? TimeoutSeconds { get; set; }
}

/// <summary>An on-demand command invoked with arb x &lt;extension&gt; &lt;command&gt;.</summary>
internal sealed class ExtensionCommandSpec
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("run")]
    public List<string> Run { get; set; } = [];
}

[TomlSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[TomlSerializable(typeof(ExtensionManifest))]
[TomlSerializable(typeof(Tomlyn.Model.TomlTable))]
internal partial class ExtensionManifestContext : TomlSerializerContext;

internal static class ExtensionManifestStore
{
    public const string FileName = "arborist-extension.toml";

    public static string ManifestPath(string folder)
        => Path.Combine(folder, FileName);

    public static ExtensionManifest Load(string folder)
    {
        string path = ManifestPath(folder);
        if (!File.Exists(path))
        {
            throw new ArbException(
                "ext-not-found",
                $"'{folder}' has no {FileName}.",
                "Point arb ext install at an extension folder with an arborist-extension.toml manifest.",
                7);
        }

        ExtensionManifest manifest;
        try
        {
            manifest = TomlSerializer.Deserialize(File.ReadAllText(path), ExtensionManifestContext.Default.ExtensionManifest)
                ?? throw new ArbException("invalid-manifest", $"{path} is empty.", "Fix the manifest, then install again.", 1);
        }
        catch (TomlException e)
        {
            throw new ArbException(
                "invalid-manifest",
                $"{path} is not valid TOML: {e.Message.Split('\n')[0]}",
                "Fix the manifest, then install again.",
                1);
        }

        if (manifest.SchemaVersion != 1)
        {
            throw new ArbException(
                "invalid-manifest",
                $"{path} has schema_version {manifest.SchemaVersion}; arb expects 1.",
                "Update the extension for this version of arb.",
                1);
        }

        if (string.IsNullOrWhiteSpace(manifest.Id)
            || !manifest.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            throw new ArbException(
                "invalid-manifest",
                $"{path} needs an id of letters, digits, '-', '_', and '.'.",
                "Set id in the manifest, then install again.",
                1);
        }

        foreach (ExtensionHook hook in manifest.Hooks)
        {
            if (hook.Run.Count == 0)
            {
                throw new ArbException(
                    "invalid-manifest",
                    $"Hook '{hook.On}' in {path} has an empty run array.",
                    "Commands are argv arrays, for example run = [\"./generate.sh\"].",
                    1);
            }
        }

        foreach (ExtensionCommandSpec command in manifest.Commands)
        {
            if (string.IsNullOrWhiteSpace(command.Name) || command.Run.Count == 0)
            {
                throw new ArbException(
                    "invalid-manifest",
                    $"A command in {path} needs a name and a run array.",
                    "Commands are argv arrays, for example run = [\"./generate.sh\"].",
                    1);
            }
        }

        return manifest;
    }

    /// <summary>A hash over every file in the folder, so a changed extension must be trusted again (AC-X8).</summary>
    public static string ContentHash(string folder)
    {
        IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal))
        {
            byte[] name = System.Text.Encoding.UTF8.GetBytes(Path.GetRelativePath(folder, file));
            hash.AppendData(name);
            using FileStream stream = File.OpenRead(file);
            byte[] buffer = new byte[8192];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
