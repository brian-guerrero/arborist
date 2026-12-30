using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>How arb's worktrees look to git itself: a new branch tracks nothing, unpushed commits
/// are counted with and without an upstream (AC-S1, AC-S4, AC-P2), and a retitled grove keeps its
/// worktrees registered (AC-N13).</summary>
[TestClass]
public sealed class WorktreeGitTests : ForestTest
{
    private string Tree => TreePath("t1", "repo-a");

    private async Task ForestAsync()
    {
        await AddRepos("repo-a");
        await NewGrove("t1");
    }

    /// <summary>Commits with an old date, so that the tree is a `stale` prune candidate and only
    /// unpushed commits can keep it.</summary>
    private void CommitStaleWork(string line)
    {
        Variables["GIT_COMMITTER_DATE"] = "2020-01-01T00:00:00Z";
        CommitFile(Tree, "work.txt", line, line);
        Variables["GIT_COMMITTER_DATE"] = null;
    }

    private async Task AssertAheadAsync(string expected, string why)
    {
        CliResult status = await RunCli("status", "t1", "--json", "--offline");
        Assert.AreEqual(expected, status.Text("groves[0].trees[0].ahead"), why);
    }

    private async Task AssertPruneKeepsUnpushedAsync()
    {
        CliResult apply = await RunCli("prune", "--apply", "--yes", "--offline", "--json");
        StringAssert.Contains(apply.Text("skipped[0].why"), "unpushed", apply.Output);
        Assert.IsTrue(Directory.Exists(Tree), "unpushed commits lock the tree");
    }

    [TestMethod]
    public async Task ANewBranchHasNoUpstream()
    {
        await ForestAsync();

        Assert.AreEqual(string.Empty, Git(Tree, "for-each-ref", "--format=%(upstream)", "refs/heads/t1"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnpushedCommitsLockTheTreeUntilTheyArePushed(bool setUpstream)
    {
        await ForestAsync();
        string[] push = setUpstream ? ["push", "-q", "-u", "origin", "t1"] : ["push", "-q", "origin", "t1"];

        CommitStaleWork("one");
        await AssertAheadAsync("1", "never pushed");
        await AssertPruneKeepsUnpushedAsync();

        Git(Tree, push);
        await AssertAheadAsync("0", "pushed");

        CommitStaleWork("two");
        await AssertAheadAsync("1", "one commit since the push");
        await AssertPruneKeepsUnpushedAsync();

        Git(Tree, push);
        CliResult apply = await RunCli("prune", "--apply", "--yes", "--offline", "--json");
        Assert.AreEqual(0, apply.ExitCode, apply.Output);
        Assert.IsFalse(Directory.Exists(Tree), "a pushed tree can be pruned: " + apply.Output);
    }

    [TestMethod]
    public async Task CommitsStayUnpushedWhenTheUpstreamBranchIsGone()
    {
        await ForestAsync();
        CommitStaleWork("one");
        Git(Tree, "push", "-q", "-u", "origin", "t1");
        CommitStaleWork("two");
        Git(Tree, "push", "-q", "origin", "--delete", "t1");

        await AssertAheadAsync("2", "neither commit is on the remote any more");
        await AssertPruneKeepsUnpushedAsync();
    }

    [TestMethod]
    public async Task CommitsOfARemoteStartPointAreNotUnpushed()
    {
        await AddRepos("repo-a");
        string source = SourcePath("repo-a");
        Git(source, "checkout", "-q", "-b", "develop");
        CommitFile(source, "develop.txt", "develop", "develop work");
        Git(source, "push", "-q", "origin", "develop");
        CliResult created = await RunCli("new", "t1", "--repos", "repo-a", "--from", "origin/develop", "--json");
        Assert.AreEqual(0, created.ExitCode, created.Output);

        await AssertAheadAsync("0", "the grove has no commit of its own");
    }

    [TestMethod]
    public async Task PromptCountsCommitsWithoutAnUpstream()
    {
        await ForestAsync();
        CommitFile(Tree, "work.txt", "one", "one");

        CliResult prompt = await RunCliIn(Tree, "prompt");

        Assert.AreEqual("t1 ↑1", prompt.StdOut.Trim());
    }

    [TestMethod]
    public async Task PruneDeletesAMergedBranchWhateverTheSourceCloneHasCheckedOut()
    {
        await ForestAsync();
        MergeGroveIntoMain("t1", "repo-a");
        Git(SourcePath("repo-a"), "checkout", "-q", "-b", "other", "main~1");

        CliResult apply = await RunCli("prune", "--apply", "--yes", "--offline", "--json");

        Assert.IsFalse(Directory.Exists(Tree), apply.Output);
        Assert.AreEqual(string.Empty, Git(SourcePath("repo-a"), "branch", "--list", "t1"), apply.Output);
    }

    [TestMethod]
    public async Task RetitleKeepsTheWorktreesRegisteredWithGit()
    {
        await AddRepos("repo-a", "repo-b");
        EditConfig("folder_slug = false", "folder_slug = true");
        CliResult created = await RunCli("new", "t1", "Old", "--repos", "repo-a,repo-b", "--json");
        Assert.AreEqual(0, created.ExitCode, created.Output);

        CliResult retitle = await RunCli("grove", "retitle", "t1", "New", "--json");

        Assert.AreEqual(0, retitle.ExitCode, retitle.Output);
        foreach (string repo in new[] { "repo-a", "repo-b" })
        {
            string worktrees = Git(SourcePath(repo), "worktree", "list", "--porcelain");
            StringAssert.Contains(worktrees, TreePath("t1-New", repo));
            Assert.IsFalse(worktrees.Contains("prunable", StringComparison.Ordinal), worktrees);
            Git(SourcePath(repo), "worktree", "prune", "--expire=now");
            Assert.AreEqual("t1", Git(TreePath("t1-New", repo), "branch", "--show-current"));
        }
    }
}
