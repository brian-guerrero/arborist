using System.Text.Json.Nodes;

using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>Prune is a dry run by default, applies exactly the candidates, undoes, keeps
/// branches on request, and refuses dirty or locally-committed trees (AC-P1..P6).</summary>
[TestClass]
public sealed class PruneTests : ForestTest
{
    private async Task ForestAsync()
    {
        await AddRepos("repo-a", "repo-b");    }

    /// <summary>A grove whose branch was worked on and merged into main in every repo: a clean
    /// `merged` candidate.</summary>
    private async Task MergeGroveAsync(string grove, params string[] repos)
    {
        CliResult created = await RunCli("new", grove, "--repos", string.Join(',', repos), "--json");
        Assert.AreEqual(0, created.ExitCode, created.StdErr);
        foreach (string repo in repos)
        {
            MergeGroveIntoMain(grove, repo);
        }
    }

    private async Task<CliResult> PruneAsync(params string[] extra)
        => await RunCli(["prune", .. extra, "--json"]);

    [TestMethod]
    public async Task DryRunListsMergedCandidatesWithReasonsAndRemovesNothing()
    {
        await ForestAsync();
        await MergeGroveAsync("prunable", "repo-a", "repo-b");

        CliResult dryRun = await PruneAsync();

        Assert.AreEqual(0, dryRun.ExitCode, dryRun.StdErr);
        Assert.AreEqual("true", dryRun.Text("dryRun"));
        JsonNode[] candidates = dryRun.Json["candidates"]!.AsArray().Where(c => c?["grove"]?.ToString() == "prunable").Select(c => c!).ToArray();
        Assert.AreEqual(2, candidates.Length);
        Assert.AreEqual("merged", candidates[0]["reason"]!.ToString());
        Assert.AreEqual("true", candidates[0]["safe"]!.ToString());
        Assert.IsTrue(Directory.Exists(TreePath("prunable", "repo-a")), "a dry run removes nothing");
    }

    [TestMethod]
    public async Task ApplyRemovesTheCandidatesAndUndoRestoresThem()
    {
        await ForestAsync();
        await MergeGroveAsync("prunable", "repo-a", "repo-b");

        CliResult apply = await PruneAsync("--apply", "--yes");

        Assert.AreEqual(0, apply.ExitCode, apply.StdErr);
        Assert.IsTrue(apply.Json["removed"]!.AsArray().Any(r => r?.ToString().EndsWith("/prunable/repo-a", StringComparison.Ordinal) == true), apply.StdOut);
        Assert.IsFalse(Directory.Exists(GrovePath("prunable")));

        CliResult undo = await RunCli("undo", "--json");
        Assert.AreEqual(0, undo.ExitCode, undo.StdErr);
        Assert.IsTrue(Directory.Exists(TreePath("prunable", "repo-a")) && Directory.Exists(TreePath("prunable", "repo-b")));
        Assert.AreEqual("active", (await RunCli("status", "prunable", "--json", "--offline")).Text("groves[0].state"));
    }

    [TestMethod]
    public async Task ADirtyTreeIsSkippedAndThePartialGroveStaysIntact()
    {
        await ForestAsync();
        await MergeGroveAsync("prunable", "repo-a", "repo-b");
        File.AppendAllText(Path.Combine(TreePath("prunable", "repo-a"), "README.md"), "dirty" + Environment.NewLine);

        CliResult apply = await PruneAsync("--apply", "--yes");

        Assert.IsTrue(apply.Json["skipped"]!.AsArray().Any(s => s?["why"]?.ToString().Contains("uncommitted", StringComparison.Ordinal) == true), apply.StdOut);
        CollectionAssert.Contains(apply.Json["partial"]!.AsArray().Select(p => p!.ToString()).ToArray(), "prunable");
        Assert.IsTrue(Directory.Exists(TreePath("prunable", "repo-b")), "a partial grove keeps its remaining trees");
    }

    [TestMethod]
    public async Task AMergedBranchWithLocalCommitsIsUnsafeUnlessForced()
    {
        await ForestAsync();
        await MergeGroveAsync("prunable", "repo-a");
        string tree = TreePath("prunable", "repo-a");
        CommitFile(tree, "README.md", "extra", "extra local commit");

        CliResult dryRun = await PruneAsync();
        JsonNode? candidate = dryRun.Json["candidates"]!.AsArray().FirstOrDefault(c => c?["grove"]?.ToString() == "prunable" && c["repo"]?.ToString() == "repo-a");
        Assert.AreEqual("unsafe", candidate?["reason"]?.ToString());

        CliResult apply = await PruneAsync("--apply", "--yes");
        Assert.AreEqual(1, apply.Json["skipped"]!.AsArray().Count(s => s?["grove"]?.ToString() == "prunable" && s["repo"]?.ToString() == "repo-a"));
        Assert.IsTrue(Directory.Exists(tree), "an unsafe tree is not removed without --force-local-commits");
    }

    [TestMethod]
    public async Task KeepBranchKeepsTheBranchesSoUndoRestoresTheTrees()
    {
        await ForestAsync();
        await MergeGroveAsync("keeper", "repo-a", "repo-b");

        CliResult apply = await PruneAsync("--apply", "--keep-branch", "--yes");

        Assert.IsTrue(apply.Json["removed"]!.AsArray().Any(r => r?.ToString().EndsWith("/keeper/repo-a", StringComparison.Ordinal) == true), apply.StdOut);
        Assert.IsFalse(Directory.Exists(GrovePath("keeper")));
        foreach (string repo in new[] { "repo-a", "repo-b" })
        {
            Assert.AreEqual("refs/heads/keeper", Git(SourcePath(repo), "show-ref", "--verify", "refs/heads/keeper").Split(' ')[1].Trim(), "the branch stays in " + repo);
        }

        CliResult undo = await RunCli("undo", "--json");
        Assert.AreEqual(0, undo.ExitCode, undo.StdErr);
        Assert.IsTrue(Directory.Exists(TreePath("keeper", "repo-a")) && Directory.Exists(TreePath("keeper", "repo-b")));
        Assert.AreEqual("keeper", Git(TreePath("keeper", "repo-a"), "branch", "--show-current"));
    }

    [TestMethod]
    public async Task AFullyPrunedGroveLeavesTheState()
    {
        await ForestAsync();
        await MergeGroveAsync("gone", "repo-a");
        await PruneAsync("--apply", "--yes");

        CliResult status = await RunCli("status", "--json", "--offline");

        Assert.AreEqual(0, status.Json["groves"]!.AsArray().Count(g => g?["name"]?.ToString() == "gone"));
    }

    /// <summary>A grove with two commits, pushed to its own branch on origin.</summary>
    private async Task PushedGroveAsync(string grove)
    {
        await NewGrove(grove);
        string tree = TreePath(grove, "repo-a");
        CommitFile(tree, "one.txt", "one", "first");
        CommitFile(tree, "two.txt", "two", "second");
        Git(tree, "push", "-q", "-u", "origin", grove);
    }

    /// <summary>Changes main on origin from another clone, as a merge button does, and fetches it.
    /// The source clone's own main stays behind.</summary>
    private void OnServer(Action<string> change)
    {
        string server = Path.Combine(Root, "server");
        if (!Directory.Exists(server))
        {
            Git(Root, "clone", "-q", Path.Combine(Root, "remotes", "repo-a.git"), server);
            Git(server, "config", "user.name", "server");
            Git(server, "config", "user.email", "server@example.com");
        }

        Git(server, "fetch", "-q");
        change(server);
        Git(server, "push", "-q", "origin", "main");
        Git(SourcePath("repo-a"), "fetch", "-q");
    }

    private void SquashMergeOnServer(string grove) => OnServer(server =>
    {
        Git(server, "merge", "-q", "--squash", "origin/" + grove);
        Git(server, "commit", "-qm", "squash " + grove);
        CommitFile(server, "later.txt", "later", "main moves on");
    });

    private async Task<JsonNode?> CandidateAsync(string grove, params string[] extra)
        => (await PruneAsync(extra)).Json["candidates"]!.AsArray().FirstOrDefault(c => c?["grove"]?.ToString() == grove);

    [TestMethod]
    public async Task ABranchSquashMergedOnTheServerIsMergedAndAFreshBranchIsNot()
    {
        await AddRepos("repo-a");
        await PushedGroveAsync("squashed");
        await NewGrove("fresh-before");
        SquashMergeOnServer("squashed");
        await NewGrove("fresh-after");

        CliResult dryRun = await PruneAsync();
        CliResult apply = await PruneAsync("--apply", "--yes");

        JsonNode candidate = dryRun.Json["candidates"]!.AsArray().Single()!;
        Assert.AreEqual("squashed", candidate["grove"]!.ToString());
        Assert.AreEqual("merged", candidate["reason"]!.ToString());
        Assert.AreEqual("true", candidate["safe"]!.ToString());
        Assert.IsFalse(Directory.Exists(GrovePath("squashed")), apply.Output);
        Assert.IsTrue(Directory.Exists(TreePath("fresh-before", "repo-a")) && Directory.Exists(TreePath("fresh-after", "repo-a")), "a fresh grove was removed");
    }

    [TestMethod]
    public async Task ABranchThatMergedMainInIsMergedOnceItIsSquashed()
    {
        await AddRepos("repo-a");
        await PushedGroveAsync("updated");
        string tree = TreePath("updated", "repo-a");
        OnServer(server => CommitFile(server, "other.txt", "other", "main moves on"));
        Git(tree, "merge", "-q", "--no-edit", "origin/main");
        CommitFile(tree, "three.txt", "three", "third");
        Git(tree, "push", "-q");
        Assert.IsNull(await CandidateAsync("updated"));

        SquashMergeOnServer("updated");

        Assert.AreEqual("merged", (await CandidateAsync("updated"))?["reason"]?.ToString());
    }

    [TestMethod]
    [DataRow("merge")]
    [DataRow("rebase")]
    public async Task ABranchMergedOnTheServerIsMergedWhileTheLocalMainIsBehind(string how)
    {
        await AddRepos("repo-a");
        await PushedGroveAsync("landed");
        OnServer(server =>
        {
            CommitFile(server, "other.txt", "other", "main moves on");
            string[] merge = how == "merge" ? ["merge", "-q", "--no-ff", "origin/landed"] : ["cherry-pick", "origin/main..origin/landed"];
            Git(server, merge);
        });

        Assert.AreEqual("merged", (await CandidateAsync("landed"))?["reason"]?.ToString());
    }

    [TestMethod]
    public async Task LocalCommitsAfterASquashMergeAreUnsafe()
    {
        await AddRepos("repo-a");
        await PushedGroveAsync("squashed");
        SquashMergeOnServer("squashed");
        string tree = TreePath("squashed", "repo-a");
        CommitFile(tree, "extra.txt", "extra", "extra local commit");

        Assert.AreEqual("unsafe", (await CandidateAsync("squashed"))?["reason"]?.ToString());
        await PruneAsync("--apply", "--yes");
        Assert.IsTrue(Directory.Exists(tree), "an unsafe tree was removed");

        // With the branch gone from origin git reports nothing ahead, yet the commit is only here.
        Git(tree, "push", "-q", "origin", "--delete", "squashed");
        await PruneAsync("--apply", "--yes");
        Assert.IsTrue(Directory.Exists(tree), "a tree with a commit that exists nowhere else was removed");
    }

    [TestMethod]
    public async Task ABranchWithOnlySomeCommitsOnMainIsNotMerged()
    {
        await AddRepos("repo-a");
        await NewGrove("partial");
        string tree = TreePath("partial", "repo-a");
        CommitFile(tree, "one.txt", "one", "first");
        CommitFile(tree, "two.txt", "two", "second");
        Git(tree, "push", "-q", "origin", "partial");
        OnServer(server =>
        {
            CommitFile(server, "other.txt", "other", "main moves on");
            Git(server, "cherry-pick", "origin/partial");
        });
        Git(SourcePath("repo-a"), "merge", "-q", "--ff-only", "origin/main");

        Assert.IsNull(await CandidateAsync("partial"));
        Assert.IsNull(await CandidateAsync("partial", "--force-local-commits"));
    }

    [TestMethod]
    public async Task AnEarlierMergeOnMainDoesNotMakeANewBranchMerged()
    {
        await AddRepos("repo-a");
        await MergeGroveAsync("earlier", "repo-a");
        await NewGrove("later");
        CommitFile(TreePath("later", "repo-a"), "one.txt", "one", "first");

        Assert.IsNull(await CandidateAsync("later"));
    }

    [TestMethod]
    public async Task ABranchWhoseCommitsCancelOutIsNotMerged()
    {
        await AddRepos("repo-a");
        await PushedGroveAsync("cancelled");
        string tree = TreePath("cancelled", "repo-a");
        Git(tree, "revert", "--no-edit", "HEAD", "HEAD~1");
        Git(tree, "push", "-q");
        OnServer(server => Git(server, "commit", "-q", "--allow-empty", "-m", "run CI again"));

        Assert.IsNull(await CandidateAsync("cancelled"));
    }
}
