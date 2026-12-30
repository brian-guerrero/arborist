using Arborist.Tests.Support;

using TerminalKey = XenoAtom.Terminal.TerminalKey;

namespace Arborist.Tests.Cli;

/// <summary>`arb herdr`, the entrypoints the herdr plugin manifest runs (AC-H1..H7), with the
/// environment herdr gives them and a stand-in for herdr itself. <see cref="HerdrTests"/> runs the
/// same manifest in a real herdr.</summary>
[TestClass]
[DoNotParallelize]
public sealed class HerdrPluginTests : ForestTest
{
    private string HerdrLog => Path.Combine(Root, "herdr.log");

    [TestInitialize]
    public async Task Initialize()
    {
        await AddRepos("repo-a");
        await NewGrove("t9");
        await NewGrove("t90");

        // A running herdr that has a workspace for each grove.
        InstallStub("herdr", $$$"""
            echo "$@" >> '{{{HerdrLog}}}'
            echo '{"result":{"workspaces":[{"workspace_id":"w9","label":"t9"},{"workspace_id":"w90","label":"t90"}]}}'
            """);
    }

    private void Context(string json) => Variables["HERDR_PLUGIN_CONTEXT_JSON"] = json;

    private void AssertFocused(string workspace)
        => StringAssert.Contains(File.ReadAllText(HerdrLog), "workspace focus " + workspace + "\n");

    /// <summary>Runs a view with lines waiting on stdin, for the prompts outside the views.</summary>
    private CliResult RunViewWithInput(string input, string[] args, params Action<ViewDriver>[] views)
    {
        TextReader stdin = Console.In;
        using StringReader lines = new(input);
        Console.SetIn(lines);
        try
        {
            // Opening a view makes .NET read the real stdin again, where a prompt would wait
            // forever, so the lines are put back before the view closes.
            return RunView(args, [.. views.Select(script => (Action<ViewDriver>)(view =>
            {
                Console.SetIn(lines);
                script(view);
            }))]);
        }
        finally
        {
            Console.SetIn(stdin);
        }
    }

    [TestMethod]
    public async Task AClickedLinkOpensItsGrove()
    {
        Variables["HERDR_PLUGIN_CLICKED_URL"] = "arborist://grove/t90";
        Variables["ARB_GROVE_KEY"] = "t9";

        CliResult open = await RunCli("herdr", "open");

        Assert.AreEqual(0, open.ExitCode, open.Output);
        AssertFocused("w90");
    }

    [TestMethod]
    [DataRow("focused_pane_cwd")]
    [DataRow("workspace_cwd")]
    public async Task OpenUsesTheGroveThatContainsTheDirectoryNotOneWithThatPrefix(string field)
    {
        Context($$"""{"{{field}}":"{{TreePath("t90", "repo-a")}}"}""");

        CliResult open = await RunCli("herdr", "open");

        Assert.AreEqual(0, open.ExitCode, open.Output);
        AssertFocused("w90");
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("not json")]
    [DataRow("""{"workspace_cwd":"/"}""")]
    public async Task OpenWithoutAGroveInTheContextSaysSo(string context)
    {
        Context(context);

        CliResult open = await RunCli("herdr", "open");

        Assert.AreEqual(7, open.ExitCode, open.Output);
        StringAssert.Contains(open.StdErr, "no grove in this herdr context");
    }

    [TestMethod]
    public void TheStatusPaneIsTheWatchingDashboardOfItsGrove()
    {
        Variables["ARB_GROVE_KEY"] = "t9";

        CliResult status = RunView(["herdr", "status"], view =>
        {
            view.WaitFor("(watching)");
            view.WaitFor("repo-a");
            view.Hides("t90");
            view.Type("q");
        });

        Assert.AreEqual(0, status.ExitCode, status.Output);
    }

    [TestMethod]
    public void ThePickerOpensTheChosenGrovesWorkspace()
    {
        CliResult pick = RunView(["herdr", "pick"], view =>
        {
            view.WaitFor("Select a grove");
            view.Type("t90");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, pick.ExitCode, pick.Output);
        AssertFocused("w90");
    }

    [TestMethod]
    public void CancellingThePickerClosesThePaneQuietly()
    {
        CliResult pick = RunView(["herdr", "pick"], view =>
        {
            view.WaitFor("Select a grove");
            view.Key(TerminalKey.Escape);
        });

        Assert.AreEqual(0, pick.ExitCode, pick.Output);
        Assert.AreEqual(string.Empty, pick.Output);
    }

    [TestMethod]
    public void NewAsksForTheKeyAndTitleThenTheRepositories()
    {
        CliResult created = RunViewWithInput("t91\nmy-title\n\n", ["herdr", "new"], view =>
        {
            view.WaitFor("Select repositories");
            view.Type(" a");
        });

        Assert.AreEqual(0, created.ExitCode, created.Output);
        Assert.IsTrue(Directory.Exists(TreePath("t91", "repo-a")), created.Output);
        StringAssert.Contains(created.StdErr, "press Enter to close");
    }

    [TestMethod]
    public void AnErrorStaysReadableUntilEnter()
    {
        CliResult created = RunViewWithInput("t9\n\n\n", ["herdr", "new"], view =>
        {
            view.WaitFor("Select repositories");
            view.Type(" a");
        });

        Assert.AreNotEqual(0, created.ExitCode);
        StringAssert.Contains(created.StdErr, "hint:");
        StringAssert.Contains(created.StdErr, "press Enter to close");
    }

    [TestMethod]
    [DataRow("sync", "Updated 1 tree(s)")]
    [DataRow("rebase", "Rebased 1 tree(s)")]
    public void SyncAndRebaseRunForTheContextsGroveOnly(string command, string expected)
    {
        Context($$"""{"workspace_cwd":"{{TreePath("t90", "repo-a")}}"}""");

        CliResult result = RunViewWithInput("\n", ["herdr", command]);

        Assert.AreEqual(0, result.ExitCode, result.Output);
        StringAssert.Contains(result.StdErr, expected);
        StringAssert.Contains(result.StdErr, "press Enter to close");
    }

    [TestMethod]
    public void SyncOutsideAGroveOffersThePicker()
    {
        CliResult result = RunViewWithInput("\n", ["herdr", "sync"], view =>
        {
            view.WaitFor("Select a grove");
            view.Type("t90");
            view.Key(TerminalKey.Enter);
        });

        Assert.AreEqual(0, result.ExitCode, result.Output);
    }

    [TestMethod]
    public async Task AWorktreeEventRegistersItsRepositoryOnce()
    {
        MakeRepo("repo-evt");
        Variables["HERDR_PLUGIN_EVENT_JSON"] = """{"data":{"workspace":{"worktree":{"repo_root":"PATH"}}}}""".Replace("PATH", SourcePath("repo-evt"), StringComparison.Ordinal);

        Assert.AreEqual(0, (await RunCli("herdr", "worktree-created")).ExitCode);
        Assert.AreEqual(0, (await RunCli("herdr", "worktree-created")).ExitCode);

        string repos = (await RunCli("forest", "list", "--json")).StdOut;
        Assert.AreEqual(2, repos.Split("\"name\":").Length - 1, repos);
    }

    [TestMethod]
    public async Task NewLinksTheGroveInsideAHerdrPane()
    {
        Variables["HERDR_ENV"] = "1";
        using TerminalSession pane = OpenTerminal("arb new t92 --repos repo-a");

        StringAssert.Contains(await pane.Finish(), "\u001b]8;;arborist://grove/t92\u001b\\t92\u001b]8;;\u001b\\");

        CliResult piped = await RunCli("new", "t93", "--repos", "repo-a");
        Assert.IsFalse(piped.Output.Contains("arborist://", StringComparison.Ordinal), piped.Output);
    }
}
