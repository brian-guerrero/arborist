using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>sync fast-forwards and reports divergence; rebase lists conflicts, aborts, and
/// continues (AC-D1/D2); open writes a workspace file into the grove folder only (AC-O1/O2).</summary>
[TestClass]
public sealed class SyncRebaseTests : ForestTest
{
    private async Task ForestWithGroveAsync(string grove)
    {
        await AddRepos("repo-a");
        CliResult created = await RunCli("new", grove, "--repos", "repo-a", "--json");
        Assert.AreEqual(0, created.ExitCode, created.StdErr);    }

    private void UpstreamCommit(string file, string content, string message)
    {
        string source = SourcePath("repo-a");
        File.WriteAllText(Path.Combine(source, file), content + Environment.NewLine);
        Git(source, "add", file);
        Git(source, "commit", "-qm", message);
        Git(source, "push", "-q", "origin", "main");
    }

    [TestMethod]
    public async Task SyncFetchesAndFastForwards()
    {
        await ForestWithGroveAsync("sg1");
        string source = SourcePath("repo-a");
        Git(source, "pull", "-q", "--ff-only");
        UpstreamCommit("README.md", "repo-a" + Environment.NewLine + "upstream change", "upstream change");

        CliResult sync = await RunCli("sync", "sg1", "--json");

        Assert.AreEqual(0, sync.ExitCode, sync.StdErr);
        Assert.AreEqual(0, sync.Json["diverged"]!.AsArray().Count);
        Assert.AreEqual(Git(source, "rev-parse", "main"), Git(TreePath("sg1", "repo-a"), "rev-parse", "HEAD"), "the tree is fast-forwarded to upstream");
    }

    [TestMethod]
    public async Task ADivergedTreeIsReportedWithTheRebaseHint()
    {
        await ForestWithGroveAsync("sg1");
        string tree = TreePath("sg1", "repo-a");
        CommitFile(tree, "README.md", "local work", "local work");
        UpstreamCommit("README.md", "repo-a" + Environment.NewLine + "upstream work", "upstream work");

        CliResult sync = await RunCli("sync", "sg1", "--json");

        Assert.AreEqual(5, sync.ExitCode);
        Assert.IsTrue(sync.Warns("arb rebase sg1"), sync.StdOut);
    }

    [TestMethod]
    public async Task RebaseListsConflictsAbortsAndContinues()
    {
        await ForestWithGroveAsync("sg1");
        string tree = TreePath("sg1", "repo-a");
        UpstreamCommit("CONFLICT.txt", "conflict-base", "add conflict file");
        Git(tree, "reset", "-q", "--hard", "origin/main");
        File.WriteAllText(Path.Combine(tree, "CONFLICT.txt"), "local-change" + Environment.NewLine);
        Git(tree, "add", "CONFLICT.txt");
        Git(tree, "commit", "-qm", "local conflict");
        UpstreamCommit("CONFLICT.txt", "remote-change", "remote conflict");
        string before = Git(tree, "rev-parse", "HEAD");

        CliResult conflict = await RunCli("rebase", "sg1", "--json");
        Assert.AreEqual(5, conflict.ExitCode);
        Assert.IsTrue(conflict.Warns("CONFLICT.txt"), conflict.StdOut);
        Assert.IsTrue(conflict.Warns(tree), conflict.StdOut);

        CliResult abort = await RunCli("rebase", "sg1", "--abort", "--json");
        Assert.AreEqual(0, abort.ExitCode, abort.StdErr);
        Assert.AreEqual(before, Git(tree, "rev-parse", "HEAD"), "abort restores HEAD");

        await RunCli("rebase", "sg1", "--json");
        File.WriteAllText(Path.Combine(tree, "CONFLICT.txt"), "resolved" + Environment.NewLine);
        Git(tree, "add", "CONFLICT.txt");
        CliResult continued = await RunCli("rebase", "sg1", "--continue", "--json");
        Assert.AreEqual(0, continued.ExitCode, continued.StdErr);
        Assert.AreEqual(string.Empty, Git(tree, "status", "--porcelain"), "continue leaves a clean tree");
    }

    [TestMethod]
    public async Task OpenWritesAWorkspaceFileIntoTheGroveFolderOnly()
    {
        await ForestWithGroveAsync("sg1");

        CliResult open = await RunCli("open", "sg1", "--dry-run", "--json");

        Assert.AreEqual(0, open.ExitCode, open.StdErr);
        string workspace = Path.Combine(GrovePath("sg1"), "sg1.code-workspace");
        Assert.IsTrue(File.Exists(workspace), "the workspace file is generated in the grove folder (AC-O1)");
        StringAssert.Contains(await File.ReadAllTextAsync(workspace), TreePath("sg1", "repo-a"));
        Assert.AreEqual(string.Empty, Git(TreePath("sg1", "repo-a"), "status", "--porcelain"), "nothing is written inside the tree (AC-O2)");
    }
}
