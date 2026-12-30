using System.Text.Json;
using System.Text.Json.Serialization;
using Arborist.CLI.Errors;
using Arborist.CLI.Git;

namespace Arborist.CLI.Sync;

/// <summary>
/// Where a grove's trees were before arb rebase touched them, so --abort can put every tree back
/// (AC-D2), not only the one that stopped. Kept in the grove's .arborist folder from the start of
/// a run until it completes or is aborted. A later run in between adds to the record but never
/// replaces an original position.
/// </summary>
internal sealed class RebaseRecord
{
    private const int ExpectedSchemaVersion = 1;

    private readonly string _path;
    private readonly RebaseDocument _document;

    private RebaseRecord(string path, RebaseDocument document, bool exists)
    {
        _path = path;
        _document = document;
        Exists = exists;
    }

    public bool Exists { get; private set; }

    /// <summary>True when no recorded tree has been moved, so there is nothing to undo.</summary>
    public bool NothingMoved => _document.Trees.All(t => t.After is null || t.After == t.Before);

    public static RebaseRecord Open(string grovePath)
    {
        string path = Path.Combine(grovePath, ".arborist", "rebase.json");
        if (!File.Exists(path))
        {
            return new RebaseRecord(path, new RebaseDocument(), exists: false);
        }

        RebaseDocument? document;
        try
        {
            document = JsonSerializer.Deserialize(File.ReadAllText(path), RebaseJsonContext.Default.RebaseDocument);
        }
        catch (JsonException)
        {
            document = null;
        }

        if (document?.Trees is null)
        {
            throw new ArbException(
                "invalid-state",
                $"{path} is not a valid rebase record.",
                $"Back up {path}, then remove it and try again; arb can then only abort rebases that are still in progress.",
                1);
        }

        if (document.SchemaVersion != ExpectedSchemaVersion)
        {
            throw new ArbException(
                "unsupported-schema",
                $"{path} has schema version {document.SchemaVersion}; arb expects version {ExpectedSchemaVersion}.",
                "Finish or abort this rebase with the arb version that started it.",
                1);
        }

        return new RebaseRecord(path, document, exists: true);
    }

    /// <summary>Records the position of every tree that has none yet.</summary>
    public void AddMissing(IEnumerable<(string Repo, string TreePath)> trees)
    {
        bool added = false;
        foreach ((string repo, string treePath) in trees)
        {
            if (Find(repo) is null && Directory.Exists(treePath) && ReadPosition(treePath) is { } position)
            {
                _document.Trees.Add(new RebaseTree { Repo = repo, Branch = position.Branch, Before = position.Head });
                added = true;
            }
        }

        if (added)
        {
            Save();
        }
    }

    /// <summary>True when arb already rebased the tree in this run.</summary>
    public bool IsRebased(string repo) => Find(repo)?.After is not null;

    /// <summary>True when the tree is where arb last left it (or found it). For a tree with a
    /// rebase in progress, that is the position the rebase started from.</summary>
    public bool IsUntouched(string repo, string treePath)
        => Find(repo) is { } tree && ReadPosition(treePath) == new TreePosition(tree.Branch, tree.After ?? tree.Before);

    /// <summary>Notes where arb's rebase left a tree. Only call it for a tree that was untouched
    /// before the rebase: --abort discards whatever leads up to this position.</summary>
    public void SetRebased(string repo, string treePath)
    {
        if (Find(repo) is { } tree && ReadPosition(treePath) is { } position && position.Branch == tree.Branch)
        {
            tree.After = position.Head;
            Save();
        }
    }

    /// <summary>
    /// Puts a tree with no rebase in progress back to its recorded position, unless anything
    /// changed since arb rebased it. Returns true when the tree moved; <paramref name="warning"/>
    /// says why a tree was left alone, and <paramref name="failed"/> that git could not move it.
    /// </summary>
    public bool Restore(string repo, string treePath, out string? warning, out bool failed)
    {
        warning = null;
        failed = false;
        if (Find(repo) is not { } tree)
        {
            return false;
        }

        TreePosition? position = Directory.Exists(treePath) ? ReadPosition(treePath) : null;
        if (position == new TreePosition(tree.Branch, tree.Before))
        {
            return false;
        }

        string? reason = position switch
        {
            null => "it could not be read",
            { } p when p.Branch != tree.Branch => "it is on another branch now",
            { } p when p.Head != tree.After => "its HEAD moved since arb last touched it",
            _ => GitCli.TreeHasChanges(treePath) ? "it has uncommitted changes" : null,
        };

        // --keep, unlike --hard, refuses to drop a change made after the check above.
        if (reason is null && GitCli.RunToEnd(treePath, "reset", "--keep", tree.Before).ExitCode != 0)
        {
            reason = "git could not reset it";
            failed = true;
        }

        if (reason is null)
        {
            return true;
        }

        warning = LeftAlone(repo, treePath, reason);
        return false;
    }

    /// <summary>The warning for a tree --abort does not touch, with the position to go back to by hand.</summary>
    public string LeftAlone(string repo, string treePath, string reason)
    {
        string warning = $"Left {treePath} alone: {reason}.";
        return Find(repo) is { } tree
            ? $"{warning} Before the rebase, {(tree.Branch.Length > 0 ? $"'{tree.Branch}'" : "its detached HEAD")} was at {tree.Before}."
            : warning;
    }

    public void Clear()
    {
        File.Delete(_path);
        Exists = false;
    }

    private RebaseTree? Find(string repo)
        => _document.Trees.FirstOrDefault(t => string.Equals(t.Repo, repo, StringComparison.OrdinalIgnoreCase));

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = $"{_path}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_document, RebaseJsonContext.Default.RebaseDocument));

            // A new record must not replace one that another arb process just wrote.
            File.Move(temp, _path, overwrite: Exists);
            Exists = true;
        }
        catch (IOException) when (!Exists && File.Exists(_path))
        {
            throw new ArbException(
                "state-locked",
                $"Another arb process just started a rebase here ({_path}).",
                "Wait for it to finish, then try again.",
                6);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>The branch (empty when detached) and commit a tree is at, or that its rebase in
    /// progress started from; null when git cannot tell.</summary>
    private static TreePosition? ReadPosition(string treePath)
    {
        GitResult gitDir = GitCli.Run(treePath, "rev-parse", "--absolute-git-dir");
        if (gitDir.ExitCode != 0)
        {
            return null;
        }

        foreach (string state in new[] { "rebase-merge", "rebase-apply" })
        {
            string directory = Path.Combine(gitDir.StdOut, state);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            string name = Path.Combine(directory, "head-name");
            string head = Path.Combine(directory, "orig-head");
            return File.Exists(name) && File.Exists(head)
                ? new TreePosition(ShortBranch(File.ReadAllText(name).Trim()), File.ReadAllText(head).Trim())
                : null;
        }

        GitResult commit = GitCli.Run(treePath, "rev-parse", "--verify", "HEAD");
        GitResult branch = GitCli.Run(treePath, "symbolic-ref", "--quiet", "HEAD");
        return commit.ExitCode == 0
            ? new TreePosition(branch.ExitCode == 0 ? ShortBranch(branch.StdOut) : string.Empty, commit.StdOut)
            : null;
    }

    private static string ShortBranch(string reference)
        => reference.StartsWith("refs/heads/", StringComparison.Ordinal) ? reference["refs/heads/".Length..] : string.Empty;

    private sealed record TreePosition(string Branch, string Head);
}

internal sealed class RebaseDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("trees")]
    public List<RebaseTree> Trees { get; set; } = [];
}

internal sealed class RebaseTree
{
    [JsonPropertyName("repo")]
    public string Repo { get; set; } = string.Empty;

    [JsonPropertyName("branch")]
    public string Branch { get; set; } = string.Empty;

    [JsonPropertyName("before")]
    public string Before { get; set; } = string.Empty;

    /// <summary>Where arb's rebase left the tree; absent until it finished.</summary>
    [JsonPropertyName("after")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? After { get; set; }
}

[JsonSerializable(typeof(RebaseDocument))]
internal partial class RebaseJsonContext : JsonSerializerContext;
