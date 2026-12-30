using System.Text.RegularExpressions;

using Arborist.Tests.Support;

using XenoAtom.Terminal;

namespace Arborist.Tests.Views;

/// <summary>The views fit the terminal and load in the background: every size keeps the title,
/// the selected row, and the key help (or drops them in order); slow git blocks neither the
/// first frame nor navigation; PR state fills in later through a gh call gh accepts and
/// --offline skips it (AC-S3); and the prune review refuses keys until its checks finish.</summary>
[TestClass]
[DoNotParallelize]
public sealed class ResponsiveViewTests : ForestTest
{
    private const string Long = "feature-with-a-long-name-";

    [TestInitialize]
    public Task Initialize() => AddRepos("api");

    private async Task ManyGroves(int count)
    {
        for (int i = 1; i <= count; i++)
        {
            await NewGrove(Long + i.ToString("00"), "api");
        }
    }

    /// <summary>Puts a git stand-in ahead of PATH that delays every call before running the real git.</summary>
    private void SlowGit()
        => InstallStub("git", "sleep 0.4\nPATH=${PATH#*:}\nexec git \"$@\"");

    /// <summary>Puts a gh stand-in ahead of PATH that logs its calls and answers one head with a PR.</summary>
    private string FakeGh()
    {
        string log = Path.Combine(Root, "gh.log");
        InstallStub("gh", $$"""
            echo "$PWD $*" >> "{{log}}"
            sleep 0.5
            case "$*" in
                *"--head {{Long}}01 "*) echo '[{"number":7,"state":"OPEN"}]' ;;
                *) echo '[]' ;;
            esac
            """);
        return log;
    }

    [TestMethod]
    public async Task TheDashboardKeepsItsFooterBorderAndSelectionAtEverySize()
    {
        await ManyGroves(55);
        File.WriteAllText(Path.Combine(TreePath(Long + "01", "api"), "wip.txt"), "wip");

        CliResult result = RunView(["status", "--offline"], view =>
        {
            view.Resize(120, 40);
            view.WaitFor("[active]");
            view.Key(TerminalKey.End);
            view.Key(TerminalKey.Down, 30);

            foreach ((int columns, int rows) in new[] { (120, 40), (80, 24), (50, 14), (30, 8), (80, 24), (120, 40) })
            {
                view.Resize(columns, rows);
                string screen = view.Screen;
                Assert.IsTrue(screen.Contains('→'), $"no selected row at {columns}x{rows}:{Environment.NewLine}{screen}");
                Assert.IsTrue(screen.Contains("syncs", StringComparison.Ordinal), $"no key help at {columns}x{rows}:{Environment.NewLine}{screen}");
                if ((columns, rows) == (30, 8))
                {
                    Assert.IsFalse(screen.Contains("└──", StringComparison.Ordinal), $"a border at 30x8:{Environment.NewLine}{screen}");
                }
                else
                {
                    Assert.IsTrue(screen.Contains("┌ arb status", StringComparison.Ordinal), $"no title at {columns}x{rows}:{Environment.NewLine}{screen}");
                    Assert.IsTrue(screen.Contains("└──", StringComparison.Ordinal), $"no bottom border at {columns}x{rows}:{Environment.NewLine}{screen}");
                }
            }

            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    public async Task ThePickerFitsFiftyByFourteen()
    {
        await ManyGroves(55);

        CliResult result = RunView(["go"], view =>
        {
            view.Resize(50, 14);
            view.WaitFor("Enter opens");
            view.WaitFor("55 match(es)");
            view.Shows("└──");
            view.Type("55");
            view.WaitFor("1 match(es)");
            view.Key(TerminalKey.Escape);
        });

        Assert.AreEqual(2, result.ExitCode, "Esc cancels the picker");
    }

    [TestMethod]
    public async Task ThePruneReviewShortensRowsButKeepsCountsAndLocks()
    {
        await ManyGroves(2);
        File.WriteAllText(Path.Combine(TreePath(Long + "01", "api"), "wip.txt"), "wip");

        CliResult result = RunView(["prune", "--offline"], view =>
        {
            view.Resize(34, 12);
            view.WaitFor("LOCKED");
            view.WaitFor("●1");
            view.WaitFor("…");
            view.WaitFor("Space ticks");
            view.Hides(Forest);
            view.Type("?");
            view.WaitFor("fewer keys");
            view.Key(TerminalKey.Escape);
        });

        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    public async Task SlowGitBlocksNeitherTheFirstFrameNavigationNorQuitting()
    {
        await ManyGroves(1);
        SlowGit();

        CliResult result = RunView(["status", "--offline"], view =>
        {
            view.Resize(100, 30);
            view.WaitFor("reading");
            view.WaitFor(Long + "01");
            view.Key(TerminalKey.Down);
            view.Shows("reading");
            view.Shows("→   api");
            view.Type("q");
            Assert.IsTrue(view.Closed, "q waited for the refresh");
        });

        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    public async Task ASyncRunsInTheBackgroundAndFinishesWhenQuitting()
    {
        await ManyGroves(1);
        SlowGit();

        CliResult result = RunView(["status", Long + "01", "--offline"], view =>
        {
            view.Resize(100, 30);
            view.WaitFor("[active]");
            view.Type("s");
            view.WaitFor("syncing");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
        StringAssert.Contains(result.Output, "Finishing: syncing");
        StringAssert.Contains(result.Output, "synced 1 tree(s)");
    }

    [TestMethod]
    public async Task WStartsAndStopsWatching()
    {
        await ManyGroves(2);
        string wip = Path.Combine(TreePath(Long + "02", "api"), "wip.txt");

        CliResult result = RunView(["status", Long + "02", "--offline"], view =>
        {
            view.Resize(100, 30);
            view.WaitFor("[active]");
            view.Hides("●");
            view.Type("w");
            view.WaitFor("(watching)");
            File.WriteAllText(wip, "wip");
            view.WaitFor("●1");
            view.Type("w");
            view.WaitFor(text => !text.Contains("(watching)", StringComparison.Ordinal), "w did not turn watching off");
            File.Delete(wip);
            Thread.Sleep(3000);
            view.Settle();
            view.Shows("●1");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    public async Task SlashFiltersTheDashboard()
    {
        await ManyGroves(33);

        CliResult result = RunView(["status", "--offline"], view =>
        {
            view.Resize(100, 30);
            view.WaitFor("[active]");
            view.Type("/");
            view.Type("name-33");
            view.WaitFor("1 grove(s)");
            view.Hides("name-32");
            view.Type("q");
            view.WaitFor("Nothing matches");
            view.Key(TerminalKey.Escape);
            view.WaitFor(Long + "01");
            view.Key(TerminalKey.Escape);
        });

        Assert.AreEqual(0, result.ExitCode, "Esc without a filter quits");
    }

    [TestMethod]
    public async Task PRStateFillsInLaterOncePerTreeAndOfflineSkipsIt()
    {
        // gh is consulted only for a repository whose remote says GitHub.
        MakeRepo("github-api", "https://github.com/example/api.git");
        await RunCli("forest", "add", SourcePath("github-api"), "--json");
        await NewGrove(Long + "01", "github-api");
        File.WriteAllText(Path.Combine(TreePath(Long + "01", "github-api"), "wip.txt"), "wip");
        string log = FakeGh();

        CliResult result = RunView(["status", Long + "01"], view =>
        {
            view.Resize(110, 30);
            view.WaitFor("●1");
            view.WaitFor("PR #7 open");
            view.Type("q");
        });

        Assert.AreEqual(0, result.ExitCode);
        string[] calls = File.ReadAllLines(log);
        Assert.AreEqual(1, calls.Length, "one gh call: " + string.Join(" | ", calls));
        Assert.IsTrue(calls[0].StartsWith(SourcePath("github-api") + " pr list --head " + Long + "01 --state all", StringComparison.Ordinal), calls[0]);

        File.Delete(log);
        RunView(["status", Long + "01", "--offline"], view =>
        {
            view.Resize(110, 30);
            view.WaitFor("●1");
            Thread.Sleep(1000);
            view.Settle();
            view.Type("q");
        });
        Assert.IsFalse(File.Exists(log), "--offline still called gh");
    }

    [TestMethod]
    public async Task ThePruneReviewCannotBeTickedBeforeItsChecksFinish()
    {
        await ManyGroves(1);
        SlowGit();

        CliResult result = RunView(["prune", "--offline"], view =>
        {
            view.Resize(100, 30);
            view.WaitFor("Checking trees");
            view.Type(" ga");
            Thread.Sleep(300);
            view.Settle();
            view.Shows("Checking trees");
            view.WaitFor("0 tree(s) ticked");
            view.Key(TerminalKey.Escape);
        });
        Assert.AreEqual(0, result.ExitCode);

        result = RunView(["prune", "--offline"], view =>
        {
            view.WaitFor("Checking trees");
            view.Settle();
            view.Key(TerminalKey.Escape);
            view.WaitFor(_ => view.Closed, "Esc did not close the review");
            view.Shows("Checking trees");
        });
        Assert.AreEqual(0, result.ExitCode);
    }

    [TestMethod]
    public async Task NoColorKeepsTheSymbolsAndDropsTheColors()
    {
        await ManyGroves(1);
        File.WriteAllText(Path.Combine(TreePath(Long + "01", "api"), "wip.txt"), "wip");
        string colored = string.Empty;
        string plain = string.Empty;

        RunView(["status", Long + "01", "--offline"], view =>
        {
            view.Resize(100, 30);
            view.WaitFor("●1");
            colored = view.RawOutput;
            view.Type("q");
        });
        RunView(["status", Long + "01", "--offline", "--no-color"], view =>
        {
            view.Resize(100, 30);
            view.WaitFor("●1");
            plain = view.RawOutput;
            view.Type("q");
        });

        Assert.IsTrue(Colors(colored).Count > Colors(plain).Count, $"--no-color did not change the colors used ({Colors(colored).Count} vs {Colors(plain).Count})");
    }

    /// <summary>The distinct SGR sequences (colors and attributes) in a frame's raw output.</summary>
    private static HashSet<string> Colors(string raw)
        => Regex.Matches(raw, @"\x1b\[([0-9;]*)m").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
}
