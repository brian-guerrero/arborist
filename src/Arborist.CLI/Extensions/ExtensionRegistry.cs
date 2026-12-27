using System.Text.Json;
using System.Text.Json.Serialization;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Output;
using Arborist.CLI.State;

namespace Arborist.CLI.Extensions;

internal sealed class ExtensionRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "0.1.0";

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("trustedHash")]
    public string? TrustedHash { get; set; }
}

internal sealed class ExtensionRegistryDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("extensions")]
    public List<ExtensionRecord> Extensions { get; set; } = [];
}

[JsonSerializable(typeof(ExtensionRegistryDocument))]
[JsonSerializable(typeof(ExtListResult))]
internal partial class ExtensionJsonContext : JsonSerializerContext;

internal static class ExtensionRegistry
{
    private static string RegistryPath => Path.Combine(StateStore.ResolveHome(), "extensions.json");

    private static string ManagedRoot => Path.Combine(StateStore.ResolveHome(), "extensions");

    public static List<ExtensionRecord> Load()
    {
        string path = RegistryPath;
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return (JsonSerializer.Deserialize(File.ReadAllText(path), ExtensionJsonContext.Default.ExtensionRegistryDocument)
                ?? new ExtensionRegistryDocument()).Extensions;
        }
        catch (JsonException)
        {
            throw new ArbException(
                "internal",
                $"{path} is not a valid extension registry.",
                "Remove the file; arb ext install will recreate it.",
                1);
        }
    }

    public static void Save(List<ExtensionRecord> extensions)
    {
        string path = RegistryPath;
        Directory.CreateDirectory(StateStore.ResolveHome());
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(
            new ExtensionRegistryDocument { Extensions = extensions },
            ExtensionJsonContext.Default.ExtensionRegistryDocument));
        File.Move(temp, path, overwrite: true);
    }

    public static ExtensionRecord Find(List<ExtensionRecord> registry, string id)
        => registry.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArbException(
                "ext-not-found",
                $"Extension '{id}' is not installed.",
                "Run arb ext list to see installed extensions, or arb ext install <path>.",
                7);

    /// <summary>Trust state per AC-X8: trusted only when enabled, the recorded hash matches, and the manifest allows this arb.</summary>
    public static string TrustState(ExtensionRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.TrustedHash))
        {
            return "untrusted";
        }

        if (!Directory.Exists(record.Path))
        {
            return "missing";
        }

        return string.Equals(ExtensionManifestStore.ContentHash(record.Path), record.TrustedHash, StringComparison.Ordinal)
            ? "trusted"
            : "changed";
    }

    /// <summary>The extensions whose hooks may run, in install order (AC-X3).</summary>
    public static List<(ExtensionRecord Record, ExtensionManifest Manifest)> Runnable(
        List<ExtensionRecord> registry,
        ArboristConfig config,
        List<string> warnings)
    {
        List<(ExtensionRecord, ExtensionManifest)> runnable = [];
        foreach (ExtensionRecord record in registry)
        {
            if (!record.Enabled)
            {
                continue;
            }

            if (!Directory.Exists(record.Path))
            {
                warnings.Add($"Extension '{record.Id}' is missing at {record.Path}.");
                continue;
            }

            string trust = TrustState(record);
            if (trust is "untrusted" or "changed")
            {
                warnings.Add($"Extension '{record.Id}' is {trust}; run arb ext trust {record.Id} to allow its hooks.");
                continue;
            }

            if (trust == "missing")
            {
                continue;
            }

            ExtensionManifest manifest;
            try
            {
                manifest = ExtensionManifestStore.Load(record.Path);
            }
            catch (ArbException e)
            {
                warnings.Add($"Extension '{record.Id}' was skipped: {e.Message}");
                continue;
            }

            if (manifest.MinArbVersion is { } minimum && VersionComparison.Parse(minimum) > VersionComparison.Parse(Agents.AgentsCommands.Version))
            {
                warnings.Add($"Extension '{record.Id}' needs arb {minimum}; this is {Agents.AgentsCommands.Version}.");
                continue;
            }

            runnable.Add((record, manifest));
        }

        return runnable;
    }

    /// <summary>Copies an extension folder into arb's managed directory (used by install; never deletes the source).</summary>
    public static string CopyIntoManagedRoot(ExtensionManifest manifest, string sourceFolder)
    {
        string target = Path.Combine(ManagedRoot, manifest.Id);
        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        Directory.CreateDirectory(ManagedRoot);
        foreach (string dir in Directory.EnumerateDirectories(sourceFolder, "*", SearchOption.AllDirectories)
            .Where(d => !d.Contains($"{Path.DirectorySeparatorChar}.git", StringComparison.Ordinal)))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(sourceFolder, dir)));
        }

        foreach (string file in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(sourceFolder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try
                {
                    File.SetUnixFileMode(destination, File.GetUnixFileMode(file));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // Best effort; the runner chmods a hook that cannot start.
                }
            }
        }

        return target;
    }
}

internal static class VersionComparison
{
    public static Version Parse(string version)
        => Version.TryParse(version.TrimStart('v'), out Version? parsed) ? parsed : new Version(0, 0, 0);
}
