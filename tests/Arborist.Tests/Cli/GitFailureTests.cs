using System.Text.Json.Nodes;

using Arborist.CLI.Errors;
using Arborist.CLI.Git;
using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>A slow git call costs one tree, never the whole command or a write that is under way,
/// and a failing one is reported with the line of git's output that says why.</summary>
[TestClass]
public sealed class GitFailureTests : ForestTest
{
    /// <summary>Puts a git stand-in ahead of PATH that delays the calls whose folder and arguments
    /// match a sh pattern past the limit for reads.</summary>
    private void SlowGit(string pattern)
        => InstallStub("git", $"case \"$PWD $*\" in {pattern}) sleep 3 ;; esac\nPATH=${{PATH#*:}}\nexec git \"$@\"");

    private static JsonNode Tree(CliResult status, string grove)
        => status.Json["groves"]!.AsArray().First(g => g!["name"]!.ToString() == grove)!["trees"]![0]!;

    [TestMethod]
    [DataRow("status")]
    [DataRow("rev-list")]
    public async Task StatusShowsASlowTreeAsUnknownAndKeepsTheOthers(string command)
    {
        await AddRepos("repo-a");
        await NewGrove("fast");
        await NewGrove("slow");
        MergeGroveIntoMain("slow", "repo-a");
        Git(TreePath("slow", "repo-a"), "branch", "--unset-upstream");
        SlowGit($"*'/slow/repo-a {command} '*");

        CliResult json = await RunCli("status", "--json", "--offline");
        CliResult text = await RunCli("status", "--offline");

        Assert.AreEqual(0, json.ExitCode, json.Output);
        Assert.AreEqual("fast", Tree(json, "fast")["branch"]!.ToString());
        Assert.IsNull(Tree(json, "fast")["error"]);
        StringAssert.Contains(Tree(json, "slow")["error"]!.ToString(), "timed out");
        Assert.IsNull(Tree(json, "slow")["pruneCandidate"]);
        Assert.AreEqual("active", Tree(json, "slow")["state"]!.ToString(), "the documented states stay as they are");
        Assert.IsTrue(json.Warns("'slow'"), json.StdOut);
        StringAssert.Matches(text.StdOut, new("repo-a +unknown"));
    }

    [TestMethod]
    public async Task PromptMarksASlowTreeAndCountsTheOthers()
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("g1", "repo-a,repo-b");
        File.WriteAllText(Path.Combine(TreePath("g1", "repo-b"), "wip.txt"), "wip");
        SlowGit("*'/g1/repo-a status '*");

        CliResult prompt = await RunCliIn(GrovePath("g1"), "prompt");

        Assert.AreEqual("g1 ●1 ?", prompt.StdOut.Trim(), prompt.Output);
    }

    [TestMethod]
    public async Task PruneSkipsASlowTreeAndRemovesTheOthers()
    {
        await AddRepos("repo-a");
        foreach (string grove in new[] { "fast", "slow" })
        {
            await NewGrove(grove);
            MergeGroveIntoMain(grove, "repo-a");
        }

        SlowGit("*'/slow/repo-a status '*");

        CliResult apply = await RunCli("prune", "--apply", "--yes", "--offline", "--json");

        Assert.AreEqual(0, apply.ExitCode, apply.Output);
        Assert.IsFalse(Directory.Exists(TreePath("fast", "repo-a")));
        Assert.IsTrue(Directory.Exists(TreePath("slow", "repo-a")));
        Assert.IsFalse(apply.Json["candidates"]!.AsArray().Any(c => c!["grove"]!.ToString() == "slow"), apply.StdOut);
        Assert.AreEqual("slow", apply.Text("skipped[0].grove"));
        StringAssert.Contains(apply.Text("skipped[0].why"), "timed out");
    }

    [TestMethod]
    public async Task ASlowWriteIsNotCutOff()
    {
        await AddRepos("repo-a");
        await NewGrove("done");
        MergeGroveIntoMain("done", "repo-a");
        SlowGit("*' branch -d '*");

        CliResult apply = await RunCli("prune", "--apply", "--yes", "--offline", "--json");

        Assert.AreEqual(0, apply.ExitCode, apply.Output);
        Assert.AreEqual(string.Empty, Git(SourcePath("repo-a"), "branch", "--list", "done"));
        Assert.AreEqual(0, (await RunCli("status", "--json", "--offline")).Json["groves"]!.AsArray().Count, "the forest knows the grove is gone");
    }

    [TestMethod]
    public async Task SyncKeepsTheOtherTreesWhenOneIsSlow()
    {
        await AddRepos("repo-a", "repo-b");
        await NewGrove("g1", "repo-a,repo-b");
        SlowGit("*'/repo-a show-ref '*");

        CliResult sync = await RunCli("sync", "g1", "--json");

        Assert.AreEqual(TreePath("g1", "repo-b"), sync.Text("updated[0]"), sync.Output);
        Assert.IsTrue(sync.Warns("timed out"), sync.StdOut);
    }

    [TestMethod]
    public void ANetworkCallThatTakesTooLongCleansUpBeforeItStops()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows has no signal that asks a process to stop.");
        }

        string started = Path.Combine(Root, "started");
        string held = Path.Combine(Root, "held.lock");
        string script = $"!touch '{started}' '{held}'; trap \"rm '{held}'; exit 1\" TERM; sleep 30 & wait";

        ArbException error = Assert.ThrowsExactly<ArbException>(
            () => { GitCli.RunNetwork(1500, Root, "-c", "alias.slow=" + script, "slow"); });

        StringAssert.Contains(error.Message, "timed out");
        Assert.IsTrue(File.Exists(started));
        Assert.IsTrue(SpinWait.SpinUntil(() => !File.Exists(held), 2000), "the lock is left behind");
    }

    [TestMethod]
    [DataRow("Preparing worktree\nfatal: no\nerror: later\n", "fatal: no")]
    [DataRow("Rebasing (1/2)\rerror: could not apply 1a2b3c4... work\nhint: Resolve all conflicts\n", "error: could not apply 1a2b3c4... work")]
    [DataRow("one\ntwo\n\n", "two")]
    [DataRow("", "git exited with an error")]
    public void TheErrorLineIsTheOneThatSaysWhy(string stderr, string expected)
        => Assert.AreEqual(expected, GitCli.ErrorLine(stderr));

    [TestMethod]
    public void AnArbErrorFromAParallelLoopIsFound()
    {
        ArbException error = new("git-failed", "message", "hint", 5);

        Assert.AreSame(error, ArbException.From(error));
        Assert.AreSame(error, ArbException.From(new AggregateException(new AggregateException(error))));
        Assert.IsNull(ArbException.From(new AggregateException(new InvalidOperationException())));
    }

    [TestMethod]
    public async Task AFailedNewSaysThatTheBranchExists()
    {
        await AddRepos("repo-a");
        Git(SourcePath("repo-a"), "branch", "t91");

        CliResult created = await RunCli("new", "t91", "--repos", "repo-a", "--json");

        Assert.AreEqual(5, created.ExitCode, created.Output);
        StringAssert.Contains(created.Text("error.message"), "fatal: a branch named 't91' already exists");
    }
}
