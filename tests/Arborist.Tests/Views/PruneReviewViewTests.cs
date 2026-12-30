using Arborist.Tests.Support;

using XenoAtom.Terminal;

namespace Arborist.Tests.Views;

/// <summary>The prune review: plain `arb prune` on a TTY shows the plan after a typed y and
/// removes nothing, --apply removes exactly the ticked trees, a grove row ticks all of its
/// trees, dirty trees are locked, --force-local-commits unlocks AC-P6's case, and --dry-run
/// wins over --apply (AC-P1/P2/P6, AC-Q8). Once its checks finish, the review selects the
/// first tree row, so each test starts from the grove state the key sequences assume.</summary>
[TestClass]
[DoNotParallelize]
public sealed class PruneReviewViewTests : ForestTest
{
    [TestInitialize]
    public Task Initialize() => AddRepos("repo-a", "repo-b");

    /// <summary>A clean merged candidate: worked on, merged into main, pushed.</summary>
    private async Task MergedGrove(string key, string repo)
    {
        await NewGrove(key, repo);
        MergeGroveIntoMain(key, repo);
    }

    /// <summary>A grove whose tree has uncommitted changes: listed, but locked.</summary>
    private async Task DirtyGrove(string key)
    {
        await NewGrove(key, "repo-b");
        File.AppendAllText(Path.Combine(TreePath(key, "repo-b"), "README.md"), "wip" + Environment.NewLine);
    }

    /// <summary>Waits until the review has finished checking its trees, which it does in the
    /// background; keys sent earlier are ignored.</summary>
    private static void Ready(ViewDriver view)
        => view.WaitFor(text => text.Contains("tree(s) ticked", StringComparison.Ordinal) && !text.Contains("Checking trees", StringComparison.Ordinal), "the review never became ready");

    /// <summary>Types the keys in the review, then submits with Enter, which opens the confirmation.</summary>
    private static Action<ViewDriver> Review(Action<ViewDriver> keys) => view =>
    {
        Ready(view);
        keys(view);
        view.Key(TerminalKey.Enter);
    };

    private static Action<ViewDriver> Confirm(string key) => view =>
    {
        view.WaitFor("Type y to");
        view.Type(key);
    };

    [TestMethod]
    public async Task AZeroCommitBranchIsNotAMergedCandidate()
    {
        await MergedGrove("merged", "repo-a");
        await NewGrove("manual", "repo-a,repo-b");

        CliResult dryRun = await RunCli("prune", "--json");
        CliResult status = await RunCli("status", "manual", "--json", "--offline");

        Assert.AreEqual(0, dryRun.Json["candidates"]!.AsArray().Count(c => c?["grove"]?.ToString() == "manual"));
        Assert.AreEqual(1, dryRun.Json["candidates"]!.AsArray().Count(c => c?["grove"]?.ToString() == "merged"));
        Assert.IsTrue(status.Json["groves"]![0]!["trees"]![0]!["pruneCandidate"] is null, "a fresh tree has no pruneCandidate badge");
    }

    [TestMethod]
    public async Task PlainPruneShowsThePlanAfterTheTypedYAndRemovesNothing()
    {
        await MergedGrove("merged", "repo-a");
        await NewGrove("manual", "repo-a,repo-b");

        CliResult result = RunView(["prune"], [
            view =>
            {
                view.WaitFor("Prune review (dry run)");
                view.WaitFor("0/2 ticked");
                view.Key(TerminalKey.Enter);
            },
            Confirm("y"),
        ]);

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "Would remove grove merged");
        StringAssert.Contains(result.Output, "arb prune --apply");
        Assert.IsTrue(Directory.Exists(TreePath("merged", "repo-a")), "the dry run removed a tree");
    }

    [TestMethod]
    public async Task ApplyRemovesThePreTickedCandidateAndItsBranch()
    {
        await MergedGrove("merged", "repo-a");
        await NewGrove("manual", "repo-a,repo-b");

        CliResult result = RunView(["prune", "--apply"], [Review(_ => { }), Confirm("y")]);

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsFalse(Directory.Exists(GrovePath("merged")));
        Assert.IsFalse(Git(SourcePath("repo-a"), "branch", "--list", "merged") != string.Empty, "apply kept the merged branch");
        Assert.IsTrue(Directory.Exists(TreePath("manual", "repo-a")) && Directory.Exists(TreePath("manual", "repo-b")), "apply removed an unticked fresh grove");
    }

    [TestMethod]
    public async Task TickingOneTreeRemovesOnlyItAndTheGroveKeepsTheRest()
    {
        await NewGrove("manual", "repo-a,repo-b");
        await DirtyGrove("locked");

        // Rows: 0 manual, 1 manual/repo-a (selected), 2 manual/repo-b, 3 locked, 4 locked/repo-b.
        CliResult result = RunView(["prune", "--apply"], [
            Review(view =>
            {
                view.Key(TerminalKey.Down);
                view.Type(" ");
            }),
            Confirm("y"),
        ]);

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsFalse(Directory.Exists(TreePath("manual", "repo-b")), "the ticked tree was not removed");
        Assert.IsTrue(Directory.Exists(TreePath("manual", "repo-a")), "the unticked tree was removed");
        Assert.AreEqual(1, (await RunCli("status", "manual", "--json", "--offline")).Json["groves"]![0]!["trees"]!.AsArray().Count);
        StringAssert.Contains(result.Output, "Partial grove: manual keeps its remaining trees.");
    }

    [TestMethod]
    public async Task AGroveRowTicksEveryRemovableTreeAndTheGroveGoesWhenEmpty()
    {
        await NewGrove("manual", "repo-a");
        await DirtyGrove("locked");
        await NewGrove("whole", "repo-a,repo-b");

        // Rows: 0 manual, 1 manual/repo-a (selected), 2 locked, 3 locked/repo-b, 4 whole, 5 whole/repo-a, 6 whole/repo-b.
        CliResult result = RunView(["prune", "--apply"], [
            Review(view =>
            {
                view.Key(TerminalKey.Down, 3);
                view.Type(" ");
            }),
            Confirm("y"),
        ]);

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsFalse(Directory.Exists(GrovePath("whole")), "the grove-row tick left the whole grove folder");
        Assert.IsTrue(Directory.Exists(TreePath("manual", "repo-a")), "the grove-row tick also removed manual/repo-a");
        Assert.AreEqual(0, (await RunCli("status", "--json", "--offline")).Json["groves"]!.AsArray().Count(g => g?["name"]?.ToString() == "whole"));
    }

    [TestMethod]
    public async Task SpaceMovesToTheNextTreeAndPastATickedGroveToTheNextGrove()
    {
        await NewGrove("one", "repo-a,repo-b");
        await NewGrove("two", "repo-a,repo-b");

        // Rows: 0 one, 1 one/repo-a (selected), 2 one/repo-b, 3 two, 4 two/repo-a, 5 two/repo-b.
        RunView(["prune"], view =>
        {
            Ready(view);
            view.Type("  ");
            view.Settle();
            view.Shows("2 tree(s) ticked");
            view.Key(TerminalKey.Home);
            view.Type(" ");
            view.Settle();
            view.Shows("0 tree(s) ticked");
            view.Type(" ");
            view.Settle();
            view.Shows("[2/2 ticked]");
            view.Shows("2 tree(s) ticked");
            view.Key(TerminalKey.Escape);
        });
    }

    [TestMethod]
    public async Task ADirtyTreeIsLockedAndCannotBeTicked()
    {
        await NewGrove("manual", "repo-a");
        await DirtyGrove("locked");

        // Rows: 0 manual, 1 manual/repo-a (selected), 2 locked, 3 locked/repo-b.
        CliResult result = RunView(["prune", "--apply"], view =>
        {
            Ready(view);
            view.Key(TerminalKey.Down, 2);
            view.Shows("LOCKED");
            view.Type(" ");
            view.Settle();
            view.Shows("locked/repo-b is locked");
            view.Shows("uncommitted");
            view.Key(TerminalKey.Escape);
            view.Settle();
            Assert.IsFalse(view.Closed, "Esc closes the warning first, not the review");
            view.Hides("Enter closes");
            view.Shows("0 tree(s) ticked");
            view.Key(TerminalKey.Enter);
            view.Settle();
            Assert.IsFalse(view.Closed, "Enter must not go on to the confirmation with nothing ticked");
            view.Shows("Nothing is ticked");
            view.Key(TerminalKey.Enter);
            view.Key(TerminalKey.Escape);
        });

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "Prune cancelled");
        Assert.IsTrue(Directory.Exists(TreePath("locked", "repo-b")), "the locked tree was removed");
        Assert.IsTrue(Directory.Exists(TreePath("manual", "repo-a")), "an unticked tree was removed");
    }

    [TestMethod]
    public async Task ForceLocalCommitsUnlocksAMergedBranchWithLocalCommits()
    {
        await NewGrove("manual", "repo-a");
        await DirtyGrove("locked");
        await MergedGrove("unsafe", "repo-a");
        string tree = TreePath("unsafe", "repo-a");
        CommitFile(tree, "README.md", "extra", "extra local commit");
        Assert.AreEqual("unsafe", (await RunCli("prune", "--json")).Json["candidates"]!.AsArray().First(c => c?["grove"]?.ToString() == "unsafe")!["reason"]!.ToString());

        // Rows: 0 manual, 1 manual/repo-a (selected), 2 locked, 3 locked/repo-b, 4 unsafe, 5 unsafe/repo-a.
        CliResult result = RunView(["prune", "--apply", "--force-local-commits"], [
            Review(view =>
            {
                view.Key(TerminalKey.Down, 4);
                view.Type(" ");
            }),
            Confirm("y"),
        ]);

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsFalse(Directory.Exists(GrovePath("unsafe")), "--force-local-commits left the unsafe grove");
        Assert.IsTrue(Directory.Exists(TreePath("manual", "repo-a")), "the forced apply also removed manual/repo-a");
    }

    [TestMethod]
    public async Task DryRunOverridesApplyOnATty()
    {
        await NewGrove("manual", "repo-a");
        await DirtyGrove("locked");

        CliResult result = RunView(["prune", "--apply", "--dry-run"], [
            Review(view =>
            {
                view.Shows("Prune review (dry run)");
                view.Type(" ");
            }),
            Confirm("y"),
        ]);

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "Would remove grove manual");
        Assert.IsTrue(Directory.Exists(TreePath("locked", "repo-b")) && Directory.Exists(TreePath("manual", "repo-a")), "--dry-run removed a tree");
    }

    [TestMethod]
    public async Task CtrlCCancelsTheReview()
    {
        await NewGrove("manual", "repo-a");

        CliResult result = RunView(["prune"], [view =>
        {
            Ready(view);
            view.Type("\x03");
        }]);

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "Prune cancelled");
    }

    [TestMethod]
    public async Task GroveRemoveOnTheLastTreeRemovesTheGrove()
    {
        await NewGrove("manual", "repo-a");

        CliResult remove = await RunCli("grove", "remove", "manual", "repo-a", "--json");

        Assert.AreEqual(0, remove.ExitCode, remove.StdErr);
        Assert.IsFalse(Directory.Exists(GrovePath("manual")));
        Assert.AreEqual(0, (await RunCli("status", "--json", "--offline")).Json["groves"]!.AsArray().Count(g => g?["name"]?.ToString() == "manual"));
    }

    [TestMethod]
    public async Task MetadataDoesNotKeepAFullyPrunedGroveFolderAlive()
    {
        await MergedGrove("meta", "repo-a");
        await RunCli("grove", "meta", "set", "meta", "ticket", "T-1", "--json");
        Assert.IsTrue(Directory.Exists(Path.Combine(GrovePath("meta"), ".arborist")));

        CliResult result = RunView(["prune", "--apply"], [Review(_ => { }), Confirm("y")]);

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsFalse(Directory.Exists(GrovePath("meta")));
    }

    [TestMethod]
    public async Task BackingOutOfTheConfirmationKeepsTheTickedTree()
    {
        await MergedGrove("kept", "repo-a");

        CliResult result = RunView(
            ["prune", "--apply"],
            Review(view => view.Shows("1 tree(s) ticked")),
            Confirm("x"),
            view =>
            {
                Ready(view);
                view.Key(TerminalKey.Escape);
            });

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "Prune cancelled");
        Assert.IsTrue(Directory.Exists(TreePath("kept", "repo-a")), "backing out removed the ticked tree");
    }

    /// <summary>Makes `git status` in one grove's trees slower than arb waits for a read.</summary>
    private void SlowStatus(string grove)
        => InstallStub("git", $"case \"$PWD $*\" in *'/{grove}/'*' status '*) sleep 3 ;; esac\nPATH=${{PATH#*:}}\nexec git \"$@\"");

    [TestMethod]
    public async Task ATreeThatCannotBeCheckedIsLocked()
    {
        await MergedGrove("merged", "repo-a");
        SlowStatus("merged");

        RunView(["prune", "--offline"], view =>
        {
            Ready(view);
            view.Shows("unknown");
            view.Shows("LOCKED");
            view.Shows("timed out");
            view.Type(" ");
            view.Settle();
            view.Shows("is locked");
            view.Key(TerminalKey.Enter);
            view.Settle();
            view.Shows("0 tree(s) ticked");
            view.Key(TerminalKey.Escape);
        });
    }

    [TestMethod]
    public async Task ATickedTreeThatCannotBeCheckedAgainIsSkipped()
    {
        await MergedGrove("merged", "repo-a");

        CliResult result = RunView(["prune", "--apply", "--offline"], [
            Review(_ => SlowStatus("merged")),
            Confirm("y"),
        ]);

        Assert.AreEqual(0, result.ExitCode, result.Output);
        StringAssert.Contains(result.StdErr, "Skipped merged/repo-a");
        Assert.IsTrue(Directory.Exists(TreePath("merged", "repo-a")));
    }
}
