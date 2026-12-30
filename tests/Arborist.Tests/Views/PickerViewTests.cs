using Arborist.Tests.Support;

using XenoAtom.Terminal;

namespace Arborist.Tests.Views;

/// <summary>The grove picker: an incremental filter with a visible query and match count, Enter
/// picks the highlighted row, Backspace edits, dirty badges fill in from background git reads,
/// an ambiguous prefix opens the picker pre-filtered (AC-N4), and slugs show in rows (AC-N10).</summary>
[TestClass]
[DoNotParallelize]
public sealed class PickerViewTests : ForestTest
{
    [TestInitialize]
    public Task Initialize() => AddRepos("repo-a");

    [TestMethod]
    public async Task TypingFiltersAndEnterPicksTheMatch()
    {
        await NewGrove("g1");
        await NewGrove("g2");

        CliResult result = RunView(["go"], view =>
        {
            view.WaitFor("filter:");
            view.Type("g2");
            view.WaitFor("filter: g2");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual(GrovePath("g2"), result.StdOut.Trim());
    }

    [TestMethod]
    public async Task TheFilterMatchesThroughKeyNormalization()
    {
        await NewGrove("T-90");

        CliResult result = RunView(["go"], view =>
        {
            view.WaitFor("filter:");
            view.Type("t90");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual(GrovePath("T-90"), result.StdOut.Trim());
    }

    [TestMethod]
    public async Task BackspaceEditsTheQueryBackToAMatch()
    {
        await NewGrove("g2");

        CliResult result = RunView(["go"], view =>
        {
            view.WaitFor("filter:");
            view.Type("g2z");
            view.WaitFor("0 match(es)");
            view.Key(TerminalKey.Backspace);
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual(GrovePath("g2"), result.StdOut.Trim());
    }

    [TestMethod]
    public async Task DirtyBadgesFillInWithoutBlockingThePicker()
    {
        await NewGrove("g1");
        await NewGrove("dirtyg");
        File.AppendAllText(Path.Combine(TreePath("dirtyg", "repo-a"), "README.md"), "wip" + Environment.NewLine);

        CliResult result = RunView(["go"], view =>
        {
            view.WaitFor("dirty");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual(GrovePath("g1"), result.StdOut.Trim());
    }

    [TestMethod]
    public async Task EnterWithNoMatchesDoesNothingAndEscapeCancels()
    {
        await NewGrove("g1");

        CliResult result = RunView(["go"], view =>
        {
            view.WaitFor("filter:");
            view.Type("zz");
            view.WaitFor("0 match(es)");
            view.Key(TerminalKey.Enter);
            Assert.IsFalse(view.Closed, "Enter with no matches must not pick");
            view.Key(TerminalKey.Escape);
        });

        Assert.AreEqual(2, result.ExitCode);
        Assert.AreEqual(string.Empty, result.StdOut);
        StringAssert.Contains(result.Output, "cancelled");
    }

    [TestMethod]
    public async Task AnAmbiguousPrefixOpensThePickerPreFiltered()
    {
        await NewGrove("fix-alpha");
        await NewGrove("fix-beta");

        CliResult result = RunView(["go", "fix"], view =>
        {
            view.WaitFor("filter: fix");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, result.ExitCode);
        Assert.AreEqual(GrovePath("fix-alpha"), result.StdOut.Trim());
    }

    [TestMethod]
    public async Task TheSlugShowsInTheRowNextToTheKey()
    {
        await RunCli("new", "slugged", "Pretty Title", "--repos", "repo-a", "--json");

        RunView(["go"], view =>
        {
            view.WaitFor("Pretty Title");
            view.Key(TerminalKey.Escape);
        });
    }

    [TestMethod]
    [DataRow(true, DisplayName = "--no-mouse")]
    [DataRow(false, DisplayName = "mouse = false")]
    public async Task TheKeyboardWorksWithTheMouseOff(bool flag)
    {
        await NewGrove("g1");
        if (!flag)
        {
            EditConfig("stale_days = 30", "stale_days = 30\n\n[ui]\nmouse = false");
        }

        CliResult result = RunView(flag ? ["go", "--no-mouse"] : ["go"], view =>
        {
            Assert.IsFalse(view.MouseEnabled);
            view.WaitFor("g1");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(GrovePath("g1"), result.StdOut.Trim());
    }

    [TestMethod]
    public void NewWithoutReposTicksRepositoriesWithSpaceAndAcceptsWithA()
    {
        CliResult result = RunView(["new", "g3"], view =>
        {
            view.WaitFor("Select repositories");
            view.Key(TerminalKey.Enter);
            view.Settle();
            view.Shows("No repository is ticked");
            view.Key(TerminalKey.Enter);
            view.Type(" ");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, result.ExitCode, result.Output);
        Assert.IsTrue(Directory.Exists(TreePath("g3", "repo-a")));
    }

    [TestMethod]
    public void CancellingTheRepoSelectionCreatesNothing()
    {
        CliResult result = RunView(["new", "g4"], view =>
        {
            view.WaitFor("Select repositories");
            view.Key(TerminalKey.Escape);
        });

        Assert.AreEqual(2, result.ExitCode);
        Assert.IsFalse(Directory.Exists(GrovePath("g4")));
    }
}
