using System.Text.Json;
using Arborist.CLI.Errors;
using Arborist.CLI.Output;

namespace Arborist.CLI.State;

/// <summary>Owns the XDG config directory, the forest state file, and the short-lived write lock.</summary>
internal sealed class StateStore : IDisposable
{
    private const int ExpectedSchemaVersion = 1;
    private const int LockAttempts = 20;
    private const int LockRetryMs = 50;

    private readonly FileStream? _lock;

    private StateStore(string home, FileStream? @lock)
    {
        Home = home;
        StatePath = Path.Combine(home, "forest.json");
        LockPath = Path.Combine(home, "forest.lock");
        _lock = @lock;
    }

    public string Home { get; }

    public string StatePath { get; }

    public string LockPath { get; }

    public static string ResolveHome()
    {
        string? overrideHome = Environment.GetEnvironmentVariable("ARBORIST_HOME");
        if (!string.IsNullOrWhiteSpace(overrideHome))
        {
            return Path.GetFullPath(ExpandHome(overrideHome));
        }

        if (OperatingSystem.IsWindows())
        {
            string? appData = Environment.GetEnvironmentVariable("APPDATA");
            if (!string.IsNullOrWhiteSpace(appData))
            {
                return Path.Combine(Path.GetFullPath(appData), "arborist");
            }
        }

        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string configRoot = string.IsNullOrWhiteSpace(xdg)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
            : Path.GetFullPath(ExpandHome(xdg));
        return Path.Combine(configRoot, "arborist");
    }

    public static string ExpandHome(string path)
    {
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }

        return path;
    }

    public static StateStore OpenReadOnly()
        => new(ResolveHome(), null);

    public static StateStore OpenForWrite()
    {
        string home = ResolveHome();
        Directory.CreateDirectory(home);
        string lockPath = Path.Combine(home, "forest.lock");
        return new StateStore(home, AcquireLock(lockPath));
    }

    public ForestDocument Load()
    {
        if (!File.Exists(StatePath))
        {
            return new ForestDocument
            {
                SchemaVersion = ExpectedSchemaVersion,
                Root = Path.Combine(ExpandHome("~"), "forest"),
            };
        }

        ForestDocument? document;
        try
        {
            using FileStream stream = File.OpenRead(StatePath);
            document = JsonSerializer.Deserialize(stream, ArboristJsonContext.Default.ForestDocument);
        }
        catch (JsonException)
        {
            throw new ArbException(
                "invalid-state",
                $"{StatePath} is not valid JSON.",
                $"Back up {StatePath}, then remove it and run arb forest add again.",
                1);
        }

        if (document is null)
        {
            throw new ArbException(
                "invalid-state",
                $"{StatePath} is empty.",
                $"Back up {StatePath}, then remove it and run arb forest add again.",
                1);
        }

        if (document.SchemaVersion != ExpectedSchemaVersion)
        {
            throw new ArbException(
                "unsupported-schema",
                $"{StatePath} has schema version {document.SchemaVersion}; arb expects version {ExpectedSchemaVersion}.",
                $"Back up {StatePath} and migrate it to schema version {ExpectedSchemaVersion}.",
                1);
        }

        document.Repos ??= [];
        document.Groves ??= [];
        return document;
    }

    public void Save(ForestDocument document)
    {
        document.SchemaVersion = ExpectedSchemaVersion;
        string tempPath = StatePath + ".tmp";
        try
        {
            using (FileStream stream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true }))
            {
                JsonSerializer.Serialize(writer, document, ArboristJsonContext.Default.ForestDocument);
                writer.Flush();
            }

            File.Move(tempPath, StatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    public void Dispose()
    {
        // The OS releases the file lock when this process exits, even after a crash.
        // The lock file itself stays on disk and is re-opened by the next arb process.
        _lock?.Dispose();
    }

    private static FileStream AcquireLock(string lockPath)
    {
        for (int attempt = 0; attempt < LockAttempts; attempt++)
        {
            try
            {
                // FileShare.None takes an exclusive OS lock on the file (flock on Unix),
                // which is released automatically when the process exits or crashes.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < LockAttempts - 1)
            {
                Thread.Sleep(LockRetryMs);
            }
        }

        throw new ArbException(
            "state-locked",
            $"Arborist state is locked by another process ({lockPath}).",
            "Wait for the other arb process to finish, then try again.",
            6);
    }
}
