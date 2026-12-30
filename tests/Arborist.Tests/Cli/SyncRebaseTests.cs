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

    private void UpstreamCommit(string file, string content, string message, string repo = "repo-a")
    {
        string source = SourcePath(repo);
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

    /// <summary>Commits local work in each tree of a grove and moves upstream on: repositories in
    /// <paramref name="conflicting"/> change the same file on both sides, the others rebase
    /// cleanly. Returns each tree's HEAD.</summary>
    private Dictionary<string, string> Diverge(string grove, string[] repos, params string[] conflicting)
    {
        Dictionary<string, string> heads = [];
        foreach (string repo in repos)
        {
            string tree = TreePath(grove, repo);
            CommitFile(tree, conflicting.Contains(repo) ? "SHARED.txt" : "LOCAL.txt", "local", "local work");
            UpstreamCommit("SHARED.txt", "upstream", "upstream work", repo);
            heads[repo] = Head(tree);
        }

        return heads;
    }

    private string Head(string tree) => Git(tree, "rev-parse", "HEAD");

    private void Resolve(string tree)
    {
        File.WriteAllText(Path.Combine(tree, "SHARED.txt"), "resolved\n");
        Git(tree, "add", "SHARED.txt");
    }

    private void AssertRestored(string grove, Dictionary<string, string> before)
    {
        foreach ((string repo, string head) in before)
        {
            string tree = TreePath(grove, repo);
            Assert.AreEqual(head, Head(tree), $"{repo} is back where it was");
            Assert.AreEqual(grove, Git(tree, "symbolic-ref", "--short", "HEAD"), $"{repo} is on its branch");
            Assert.AreEqual(string.Empty, Git(tree, "status", "--porcelain"), $"{repo} is clean");
        }
    }

    [TestMethod]
    public async Task AbortRestoresTreesThatRebasedBeforeTheConflict()
    {
        string[] repos = ["repo-a", "repo-b", "repo-c"];
        await AddRepos(repos);
        await NewGrove("sg1", "repo-a,repo-b,repo-c");
        Dictionary<string, string> before = Diverge("sg1", repos, "repo-b", "repo-c");

        CliResult stopped = await RunCli("rebase", "sg1", "--json");
        Assert.AreEqual(5, stopped.ExitCode, stopped.Output);
        Assert.IsTrue(stopped.Warns(TreePath("sg1", "repo-b")), stopped.StdOut);
        Assert.AreNotEqual(before["repo-a"], Head(TreePath("sg1", "repo-a")), "repo-a rebased cleanly");

        // The original positions survive --continue, which stops again at repo-c.
        Resolve(TreePath("sg1", "repo-b"));
        CliResult continued = await RunCli("rebase", "sg1", "--continue", "--json");
        Assert.AreEqual(5, continued.ExitCode, continued.Output);
        Assert.IsTrue(continued.Warns(TreePath("sg1", "repo-c")), continued.StdOut);

        CliResult abort = await RunCli("rebase", "sg1", "--abort", "--json");
        Assert.AreEqual(0, abort.ExitCode, abort.Output);
        Assert.AreEqual(3, abort.Json["updated"]!.AsArray().Count, abort.StdOut);
        AssertRestored("sg1", before);
    }

    [TestMethod]
    public async Task AbortWithoutAGroveRestoresEveryGroveOfTheRun()
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("sg1", "repo-a");
        await NewGrove("sg2", "repo-b");
        Dictionary<string, string> first = Diverge("sg1", ["repo-a"]);
        Dictionary<string, string> second = Diverge("sg2", ["repo-b"], "repo-b");

        Assert.AreEqual(5, (await RunCli("rebase", "--json")).ExitCode);
        CliResult abort = await RunCli("rebase", "--abort", "--json");

        Assert.AreEqual(0, abort.ExitCode, abort.Output);
        AssertRestored("sg1", first);
        AssertRestored("sg2", second);
    }

    [TestMethod]
    [DataRow("dirty", "uncommitted changes")]
    [DataRow("branch", "another branch")]
    [DataRow("commit", "moved since")]
    [DataRow("rebase", "not the one arb started")]
    public async Task AbortLeavesATreeThatChangedSinceAlone(string change, string reason)
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("sg1", "repo-a,repo-b");
        Dictionary<string, string> before = Diverge("sg1", ["repo-a", "repo-b"], "repo-b");
        await RunCli("rebase", "sg1", "--json");

        string tree = TreePath("sg1", "repo-a");
        switch (change)
        {
            case "dirty": File.AppendAllText(Path.Combine(tree, "LOCAL.txt"), "unsaved\n"); break;
            case "branch": Git(tree, "checkout", "-q", "-b", "other"); break;
            case "commit": CommitFile(tree, "LATER.txt", "later", "later work"); break;
            default:
                CommitFile(tree, "LATER.txt", "later", "later work");
                Git(tree, "-c", "sequence.editor=echo break >", "rebase", "-q", "-i", "HEAD~1");
                break;
        }

        string head = Head(tree);
        string status = Git(tree, "status", "--porcelain", "--branch");

        CliResult abort = await RunCli("rebase", "sg1", "--abort", "--json");

        Assert.AreEqual(5, abort.ExitCode, abort.Output);
        Assert.IsTrue(abort.Warns(reason), abort.StdOut);
        Assert.IsTrue(abort.Warns(before["repo-a"]), "the warning says where the tree was: " + abort.StdOut);
        Assert.AreEqual(head, Head(tree));
        Assert.AreEqual(status, Git(tree, "status", "--porcelain", "--branch"));
        Assert.AreEqual(before["repo-b"], Head(TreePath("sg1", "repo-b")), "the stopped tree is still restored");
    }

    [TestMethod]
    public async Task ASecondRebaseKeepsTheOriginalPositions()
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("sg1", "repo-a,repo-b");
        Dictionary<string, string> before = Diverge("sg1", ["repo-a", "repo-b"], "repo-b");
        await RunCli("rebase", "sg1", "--json");

        // Upstream moves on, so the second run rebases repo-a again before it reaches repo-b.
        UpstreamCommit("MORE.txt", "more", "more upstream work");
        string once = Head(TreePath("sg1", "repo-a"));
        Assert.AreEqual(5, (await RunCli("rebase", "sg1", "--json")).ExitCode);
        Assert.AreNotEqual(once, Head(TreePath("sg1", "repo-a")));

        CliResult abort = await RunCli("rebase", "sg1", "--abort", "--json");
        Assert.AreEqual(0, abort.ExitCode, abort.Output);
        AssertRestored("sg1", before);
    }

    [TestMethod]
    public async Task WorkCommittedBetweenTwoRebasesSurvivesAbort()
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("sg1", "repo-a,repo-b");
        Diverge("sg1", ["repo-a", "repo-b"], "repo-b");
        await RunCli("rebase", "sg1", "--json");
        string tree = TreePath("sg1", "repo-a");
        CommitFile(tree, "LATER.txt", "later", "later work");
        UpstreamCommit("MORE.txt", "more", "more upstream work");
        await RunCli("rebase", "sg1", "--json");

        CliResult abort = await RunCli("rebase", "sg1", "--abort", "--json");

        Assert.AreEqual(5, abort.ExitCode, abort.Output);
        Assert.IsTrue(abort.Warns(tree), abort.StdOut);
        Assert.IsTrue(File.Exists(Path.Combine(tree, "LATER.txt")), "the later commit is kept");
    }

    [TestMethod]
    public async Task ARunThatCouldNotStartLeavesNoRecord()
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("sg1", "repo-a,repo-b");
        Dictionary<string, string> before = Diverge("sg1", ["repo-a", "repo-b"], "repo-b");
        string tree = TreePath("sg1", "repo-a");
        File.AppendAllText(Path.Combine(tree, "LOCAL.txt"), "unsaved\n");
        Assert.AreEqual(5, (await RunCli("rebase", "sg1", "--json")).ExitCode);

        // Committing the change and starting over makes this commit the position to go back to.
        CommitFile(tree, "LOCAL.txt", "saved", "saved work");
        before["repo-a"] = Head(tree);
        Assert.AreEqual(5, (await RunCli("rebase", "sg1", "--json")).ExitCode);
        CliResult abort = await RunCli("rebase", "sg1", "--abort", "--json");

        Assert.AreEqual(0, abort.ExitCode, abort.Output);
        AssertRestored("sg1", before);
    }

    [TestMethod]
    public async Task AbortAfterAFinishedRunUndoesNothing()
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("sg1", "repo-a");
        await NewGrove("sg2", "repo-a,repo-b");
        Dictionary<string, string> other = Diverge("sg1", ["repo-a"]);
        Diverge("sg2", ["repo-b"], "repo-b");
        await RunCli("rebase", "sg2", "--json");
        Resolve(TreePath("sg2", "repo-b"));

        // The hint names no grove; only the grove whose rebase stopped is resumed.
        CliResult continued = await RunCli("rebase", "--continue", "--json");
        Assert.AreEqual(0, continued.ExitCode, continued.Output);
        AssertRestored("sg1", other);
        string rebased = Head(TreePath("sg2", "repo-b"));

        CliResult abort = await RunCli("rebase", "--abort", "--json");

        Assert.AreEqual(0, abort.ExitCode, abort.Output);
        Assert.AreEqual(0, abort.Json["updated"]!.AsArray().Count, abort.StdOut);
        Assert.AreEqual(rebased, Head(TreePath("sg2", "repo-b")));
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
