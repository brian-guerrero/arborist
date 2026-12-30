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
}
