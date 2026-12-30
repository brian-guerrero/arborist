using Arborist.Tests.Support;

using XenoAtom.Terminal;

namespace Arborist.Tests.Views;

/// <summary>The interactive status dashboard: `arb status` on a TTY opens it with grove and
/// tree rows, navigation and actions (copy path, open, sync), `p` hands over to the prune
/// review and comes back, a grove argument filters, and --watch shows its indicator.</summary>
[TestClass]
[DoNotParallelize]
public sealed class DashboardViewTests : ForestTest
{
    [TestInitialize]
    public Task Initialize() => AddRepos("repo-a", "repo-b");

    [TestMethod]
    public async Task StatusOnATtyOpensTheDashboardWithGroveAndTreeRows()
    {
        await NewGrove("g1", "repo-a");

        CliResult result = RunView(["status"], view =>
        {
            view.WaitFor("forest: " + Forest);
            view.WaitFor("g1");
            view.WaitFor("repo-a");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsFalse(result.Output.Contains("An unexpected error occurred", StringComparison.Ordinal), result.Output);
    }

    [TestMethod]
    public async Task DownSelectsATreeAndCCopiesItsPath()
    {
        await NewGrove("g1", "repo-a");
        string screen = string.Empty;

        CliResult result = RunView(["status"], view =>
        {
            view.WaitFor("repo-a");
            view.Key(TerminalKey.Down);
            view.Type("c");
            view.WaitFor(text => text.Contains("copied:", StringComparison.Ordinal) || text.Contains("clipboard unavailable", StringComparison.Ordinal), "c did not answer");
            screen = view.Screen;
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(screen, TreePath("g1", "repo-a"));
    }

    [TestMethod]
    public async Task OOpensTheSelectedGroveAndGeneratesItsWorkspaceFile()
    {
        await NewGrove("g1", "repo-a");

        CliResult result = RunView(["status"], view =>
        {
            view.WaitFor("repo-a");
            view.Type("o");
            view.WaitFor("Opened grove g1");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
        Assert.IsTrue(File.Exists(Path.Combine(GrovePath("g1"), "g1.code-workspace")), result.Output);
    }

    [TestMethod]
    public async Task SSyncsTheSelectedGrove()
    {
        await NewGrove("g1", "repo-a");
        string screen = string.Empty;

        CliResult result = RunView(["status"], view =>
        {
            view.WaitFor("repo-a");
            view.Type("s");
            view.WaitFor("synced 1 tree(s), 0 diverged");
            screen = view.Screen;
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(screen, "synced 1 tree(s), 0 diverged");
    }

    [TestMethod]
    public async Task POpensThePruneReviewAndComesBackToADashboard()
    {
        await NewGrove("g1", "repo-a");
        await NewGrove("g2", "repo-a,repo-b");

        CliResult result = RunView(["status"], [
            view =>
            {
                view.WaitFor("repo-a");
                view.Type("p");
            },
            view =>
            {
                view.WaitFor("Prune review");
                view.Key(TerminalKey.Escape);
            },
            view =>
            {
                view.WaitFor("arb status");
                view.Type("q");
            },
        ]);

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "Prune cancelled");
        Assert.IsTrue(Directory.Exists(TreePath("g1", "repo-a")) && Directory.Exists(TreePath("g2", "repo-a")), "the round trip removed trees");
    }

    [TestMethod]
    public async Task AGroveArgumentFiltersTheDashboard()
    {
        await NewGrove("g1", "repo-a");
        await NewGrove("g2", "repo-a,repo-b");

        RunView(["status", "g2"], view =>
        {
            view.WaitFor("g2");
            view.Hides("g1");
            view.Type("q");
        });
    }

    [TestMethod]
    public async Task RRefreshesTheDashboard()
    {
        await NewGrove("g1", "repo-a");

        CliResult result = RunView(["status", "--offline"], view =>
        {
            view.WaitFor("[active]");
            view.Hides("●");
            File.WriteAllText(Path.Combine(TreePath("g1", "repo-a"), "wip.txt"), "wip");
            view.Type("r");
            view.WaitFor("●1");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    public async Task WatchShowsItsIndicatorAndQuitsCleanly()
    {
        await NewGrove("g1", "repo-a");

        CliResult result = RunView(["status", "--watch"], view =>
        {
            view.WaitFor("(watching)");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    public async Task AnActionThatEndsWithAWarningOpensAPopup()
    {
        await NewGrove("g1");
        Directory.Move(Path.Combine(Root, "remotes"), Path.Combine(Root, "remotes-gone"));

        CliResult result = RunView(["status"], view =>
        {
            view.WaitFor("repo-a");
            view.Type("s");
            view.WaitFor("Could not fetch");
            view.Shows("Enter closes");
            view.Type("q");
            view.Settle();
            Assert.IsFalse(view.Closed, "keys must not reach the view under the popup");
            view.Resize(38, 9);
            view.Shows("Enter closes");
            view.Key(TerminalKey.Enter);
            view.Settle();
            view.Hides("Enter closes");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode, result.Output);
    }
}
