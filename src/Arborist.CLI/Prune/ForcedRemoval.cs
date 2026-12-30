using Arborist.CLI.Errors;
using Arborist.CLI.Git;

namespace Arborist.CLI.Prune;

/// <summary>The work that removing a forced tree takes away, as shown at the confirm step.</summary>
/// <param name="Head">The commit the tree is on.</param>
/// <param name="Files">git's status lines for uncommitted and untracked files.</param>
/// <param name="Commits">Commits that no other branch, tag, or remote branch has.</param>
internal sealed record WorkAtRisk(string Head, string[] Files, string[] Commits)
{
    public bool SameAs(WorkAtRisk other)
        => Head == other.Head && Files.SequenceEqual(other.Files) && Commits.SequenceEqual(other.Commits);
}

/// <summary>
/// Forced removals in prune (AC-P8, AC-P9): what a tree would lose, and a snapshot of it under a
/// hidden ref in the source repository, from which arb undo restores the tree.
/// </summary>
internal static class ForcedRemoval
{
    private const string RefPrefix = "refs/arb/undo/";

    /// <summary>Reads what would be lost. Throws when git cannot tell.</summary>
    public static WorkAtRisk Read(string treePath, bool keepBranch)
    {
        string head = Check(GitCli.Run(treePath, "rev-parse", "--verify", "HEAD"));
        string branch = GitCli.Run(treePath, "symbolic-ref", "--short", "-q", "HEAD").StdOut;

        // --branch puts a header first, because the first status line may start with a space,
        // which GitResult trims.
        string[] files = Lines(Check(GitCli.Run(
            treePath, "-c", "core.quotePath=false", "status", "--porcelain=v1", "--branch", "--untracked-files=normal")))[1..];
        string[] commits = keepBranch && branch.Length > 0
            ? []
            : Lines(Check(GitCli.Run(
                treePath,
                ["log", "--no-show-signature", "--format=%h %s", "HEAD", "--not", .. branch.Length > 0 ? new[] { $"--exclude={branch}" } : [], "--branches", "--tags", "--remotes"])));
        return new WorkAtRisk(head, files, commits);
    }

    /// <summary>
    /// Saves the tree's commits and its uncommitted and untracked files under a new ref, and
    /// returns that ref. Throws when anything could not be saved. The tree and its index stay as
    /// they are: the snapshot is built in a copy of the index.
    /// </summary>
    public static string Save(string repoRoot, string treePath)
    {
        string head = Check(GitCli.RunToEnd(treePath, "rev-parse", "--verify", "HEAD"));
        string index = Path.GetFullPath(Check(GitCli.RunToEnd(treePath, "rev-parse", "--git-path", "index")), treePath);
        string copy = $"{index}.arb-{Guid.NewGuid():N}";
        string commit;
        try
        {
            if (File.Exists(index))
            {
                // git compares file times with the index's own time to notice late edits.
                File.Copy(index, copy);
                File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(index));
            }

            Check(GitCli.RunWithIndex(copy, treePath, "add", "--all", "--", ":/"));

            // git records a nested repository as a bare commit id, without its files.
            string? nested = Check(GitCli.RunWithIndex(copy, treePath, "ls-files", "--stage", "-z", "--full-name", ":/"))
                .Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => entry.StartsWith("160000 ", StringComparison.Ordinal))
                .Select(entry => entry[(entry.IndexOf('\t') + 1)..])
                .FirstOrDefault(path => Path.Exists(Path.Combine(treePath, path, ".git")));
            if (nested is not null)
            {
                throw Failed($"it contains another git repository ({nested}), which arb cannot save");
            }

            string files = Check(GitCli.RunWithIndex(copy, treePath, "write-tree"));
            commit = files == Check(GitCli.RunToEnd(treePath, "rev-parse", "HEAD^{tree}"))
                ? head
                : Check(GitCli.RunToEnd(
                    treePath,
                    "-c", "user.name=arb", "-c", "user.email=arb@localhost",
                    "commit-tree", files, "-p", head, "-m", "Files saved by arb prune"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Failed(error.Message);
        }
        finally
        {
            File.Delete(copy);
            File.Delete(copy + ".lock");
        }

        string name = RefPrefix + Guid.NewGuid().ToString("N");
        Check(GitCli.RunToEnd(repoRoot, "update-ref", name, commit));
        return name;
    }

    /// <summary>
    /// Puts the saved files back into a tree that arb undo has just added, then drops the ref.
    /// Returns a warning, and keeps the ref, when that is not possible.
    /// </summary>
    public static string? Restore(string repoRoot, UndoEntry entry)
    {
        string saved = entry.Saved!;
        if (GitCli.RunToEnd(entry.Path, "rev-parse", "HEAD").StdOut != entry.Commit)
        {
            return $"Branch {entry.Branch} has changed since the prune, so the saved work was not put back into {entry.Path}. It is still in {saved}.";
        }

        // Only the files are written, so they are uncommitted again rather than staged.
        GitResult changed = GitCli.RunToEnd(repoRoot, "diff", "--quiet", "--no-ext-diff", entry.Commit!, saved);
        GitResult restore = changed.ExitCode == 0
            ? changed
            : GitCli.RunToEnd(entry.Path, "restore", $"--source={saved}", "--worktree", "--", ":/");
        if (restore.ExitCode != 0)
        {
            return $"Could not put the uncommitted files back into {entry.Path}: {GitCli.ErrorLine(restore.StdErr)}. They are still in {saved}.";
        }

        GitCli.RunToEnd(repoRoot, "update-ref", "-d", saved);
        return null;
    }

    private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string Check(GitResult result)
        => result.ExitCode == 0 ? result.StdOut : throw Failed(GitCli.ErrorLine(result.StdErr));

    private static ArbException Failed(string why) => new("git-failed", why, "Commit or move the work, then run arb prune again.", 5);
}
