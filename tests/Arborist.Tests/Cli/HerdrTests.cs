using System.Diagnostics;
using System.Text.Json.Nodes;

using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>The herdr integration against a real herdr server (AC-O3, AC-H1..H8). Each test
/// starts its own server whose config, state, sockets, and plugin registry live in the sandbox
/// (herdr keeps them all under the XDG directories), so the user's herdr is never involved.
/// Skipped where herdr is not installed.</summary>
[TestClass]
public sealed class HerdrTests : ForestTest
{
    private const string Session = "t";

    private static readonly string Plugin = Path.Combine(RepositoryRoot(), "integrations", "herdr");

    private Process? _server;

    [TestInitialize]
    public async Task Initialize()
    {
        if (!OperatingSystem.IsLinux() || !OnPath("herdr"))
        {
            Assert.Inconclusive("herdr is not installed.");
        }

        File.Delete(Path.Combine(Stubs, "herdr"));
        InstallArb();
        Variables["HERDR_SESSION"] = Session;
        foreach (string name in new[] { "XDG_CONFIG_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_RUNTIME_DIR" })
        {
            string directory = Path.Combine(Root, name["XDG_".Length..].ToLowerInvariant());
            Directory.CreateDirectory(directory);
            Variables[name] = directory;
        }

        _server = Process.Start(StartInfo(Root, "herdr", "server"));
        _server!.OutputDataReceived += (_, _) => { };
        _server.ErrorDataReceived += (_, _) => { };
        _server.BeginOutputReadLine();
        _server.BeginErrorReadLine();
        string socket = Path.Combine(Variables["XDG_CONFIG_HOME"]!, "herdr", "sessions", Session, "herdr.sock");
        Assert.IsTrue(await Eventually(() => Task.FromResult(File.Exists(socket))), "the herdr server did not start at " + socket);

        MakeRepo("repo-a");
        MakeRepo("repo-b");
        Assert.AreEqual(0, (await RunCli("init", Src, "--yes", "--json")).ExitCode);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        if (_server is not null)
        {
            await StopServer();
            if (!_server.HasExited)
            {
                _server.Kill(entireProcessTree: true);
            }

            _server.Dispose();
        }
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Arborist.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? AppContext.BaseDirectory;
    }

    private static bool OnPath(string name)
        => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, name)));

    private static async Task<bool> Eventually(Func<Task<bool>> condition)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.ElapsedMilliseconds > 10000)
            {
                return false;
            }

            await Task.Delay(100);
        }

        return true;
    }

    private async Task<JsonNode> Herdr(params string[] args)
    {
        CliResult result = await Execute(Root, "herdr", args);
        Assert.AreEqual(0, result.ExitCode, "herdr " + string.Join(' ', args) + ": " + result.Output);
        return result.Json["result"]!;
    }

    private Task StopServer() => Execute(Root, "herdr", "session", "stop", Session);

    private Task LinkPlugin() => Herdr("plugin", "link", Plugin);

    private async Task<JsonNode[]> Workspaces(string label)
        => (await Herdr("workspace", "list"))["workspaces"]!.AsArray().Where(w => w!["label"]?.ToString() == label).Select(w => w!).ToArray();

    private static void AssertWarns(CliResult result, string text)
        => Assert.IsTrue(result.Warns(text), $"no warning '{text}': {result.StdOut}");

    [TestMethod]
    public async Task ThePluginLinksWithItsPanesEventsAndLinkHandlers()
    {
        await LinkPlugin();

        JsonNode plugin = (await Herdr("plugin", "list", "--json"))["plugins"]!.AsArray().Single(p => p!["plugin_id"]!.ToString() == "arborist")!;

        string[] panes = plugin["panes"]!.AsArray().Select(p => p!["id"]!.ToString()).ToArray();
        CollectionAssert.Contains(panes, "status");
        CollectionAssert.Contains(panes, "picker");
        Assert.IsTrue(plugin["events"]!.AsArray().Any(e => e!["on"]!.ToString() == "worktree.created"), "AC-H7 event");
        Assert.IsTrue(plugin["link_handlers"]!.AsArray().Any(l => l!["pattern"]!.ToString().Contains("arborist://grove", StringComparison.Ordinal)), "AC-H6 link handler");
    }

    [TestMethod]
    public async Task NewCreatesAWorkspaceWithLivePanesAndOpenFocusesIt()
    {
        await LinkPlugin();

        AssertWarns(await NewGrove("g1", "repo-a,repo-b"), "Created herdr workspace 'g1'");

        string workspace = (await Workspaces("g1")).Single()["workspace_id"]!.ToString();
        JsonArray panes = (await Herdr("pane", "list", "--workspace", workspace))["panes"]!.AsArray();
        Assert.AreEqual(3, panes.Count, "two trees plus the status pane (AC-H5)");
        string statusPane = panes.Single(p => p!["label"]?.ToString() == "Grove status")!["pane_id"]!.ToString();

        string shown = string.Empty;
        Assert.IsTrue(
            await Eventually(async () =>
            {
                shown = (await Execute(Root, "herdr", "pane", "read", statusPane, "--lines", "30")).StdOut;
                return new[] { "g1", "repo-a", "repo-b" }.All(text => shown.Contains(text, StringComparison.Ordinal));
            }),
            "the status pane does not show the grove (AC-H3): " + shown);

        CliResult open = await RunCli("open", "g1", "--herdr", "--json");
        AssertWarns(open, "Focused existing herdr workspace 'g1'");
        Assert.AreEqual(1, (await Workspaces("g1")).Length, "open must not duplicate the workspace (AC-H5)");
    }

    [TestMethod]
    public async Task ThePickerAndGroveLinksOpenTheGrovesWorkspace()
    {
        await LinkPlugin();
        await NewGrove("g1", "repo-a,repo-b");

        string picker = (await Execute(Root, "sh", "-c", $"echo g1 | sh '{Plugin}/panes/picker.sh'")).Output;
        StringAssert.Contains(picker, "g1");
        StringAssert.Contains(picker, "grove query");
        StringAssert.Contains(picker, "Focused existing herdr workspace 'g1'", "AC-H4");

        Variables["HERDR_PLUGIN_CLICKED_URL"] = "arborist://grove/g1";
        CliResult open = await Execute(Root, "sh", Path.Combine(Plugin, "actions", "open.sh"));
        StringAssert.Contains(open.Output, "Focused existing herdr workspace 'g1'", "AC-H6");
    }

    [TestMethod]
    public async Task TheStatusPaneRendersGroveKeysAsLinks()
    {
        await NewGrove("g1", "repo-a");
        Variables["ARB_GROVE_KEY"] = "g1";

        // The pane refreshes until it is stopped.
        CliResult pane = await Execute(Root, "timeout", "4", "sh", Path.Combine(Plugin, "panes", "status.sh"));

        StringAssert.Contains(pane.StdOut, "arborist://grove/g1", "AC-H6");
    }

    [TestMethod]
    public async Task AWorktreeCreatedInHerdrRegistersItsRepository()
    {
        await LinkPlugin();
        string repo = Path.Combine(Src, "repo-evt");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "-c", "user.name=test", "-c", "user.email=test@example.com", "commit", "-q", "--allow-empty", "-m", "init");

        await Herdr("worktree", "create", "--cwd", repo, "--branch", "evt-branch", "--path", Path.Combine(Root, "wt", "evt-branch"));

        Assert.IsTrue(
            await Eventually(async () => (await RunCli("forest", "list", "--json")).Json["repos"]!.AsArray().Count(r => r!["name"]!.ToString() == "repo-evt") == 1),
            "worktree.created did not register the repository (AC-H7)");
    }

    [TestMethod]
    public async Task PruneClosesTheWorkspaceOfTheGroveItRemoves()
    {
        await NewGrove("g1", "repo-a,repo-b");
        Assert.AreEqual(1, (await Workspaces("g1")).Length);
        MergeGroveIntoMain("g1", "repo-a");
        MergeGroveIntoMain("g1", "repo-b");

        AssertWarns(await RunCli("prune", "--apply", "--yes", "--json"), "Closed herdr workspace 'g1'");

        Assert.AreEqual(0, (await Workspaces("g1")).Length);
    }

    [TestMethod]
    public async Task WithoutAServerOrWithHerdrDisabledArbBehavesTheSame()
    {
        await StopServer();

        CliResult created = await NewGrove("h8", "repo-a");
        Assert.IsFalse(created.Warns("herdr"), "auto with no server is silent: " + created.StdOut);
        Assert.IsTrue(Directory.Exists(TreePath("h8", "repo-a")));
        AssertWarns(await RunCli("open", "h8", "--herdr", "--json"), "No herdr server is running");
        AssertWarns(await RunCli("doctor", "--json"), "No herdr server");

        WriteConfig(extra: "\n[herdr]\nenabled = \"never\"\n");
        AssertWarns(await RunCli("open", "h8", "--herdr", "--json"), "herdr is not installed or disabled");
    }
}
