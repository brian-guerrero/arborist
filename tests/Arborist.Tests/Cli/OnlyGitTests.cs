using System.Diagnostics;

using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>AC-Q3: arb runs with only git installed. The child's PATH holds nothing but git,
/// so gh, herdr, and every IDE are absent, and the daily surface still works end to end:
/// registration, grove creation, status from plain git, path/go through the wrapper protocol,
/// prompt, sync, a prune dry run, open with no IDE, and a doctor that only warns.</summary>
[TestClass]
public sealed class OnlyGitTests : ForestTest
{
    [TestInitialize]
    public async Task Initialize()
    {
        string only = Path.Combine(Root, "only-bin");
        Directory.CreateDirectory(only);
        string git = Environment.GetEnvironmentVariable("PATH")!.Split(':').Select(directory => Path.Combine(directory, "git")).First(File.Exists);
        File.CreateSymbolicLink(Path.Combine(only, "git"), git);

        Variables["PATH"] = only;
        MakeRepo("api");
        MakeRepo("web");
        CliResult api = await RunCli("forest", "add", SourcePath("api"), "--json");
        CliResult web = await RunCli("forest", "add", SourcePath("web"), "--json");
        Assert.AreEqual("true", api.Text("added"), "forest add api: " + api.StdErr);
        Assert.AreEqual("true", web.Text("added"), "forest add web: " + web.StdErr);
        Assert.AreEqual("api", api.Text("repo.name"));
        Assert.AreEqual("web", web.Text("repo.name"));
    }

    [TestMethod]
    public async Task ForestListNeedsOnlyGit()
    {
        CliResult list = await RunCli("forest", "list", "--json");

        Assert.AreEqual(2, list.Json["repos"]!.AsArray().Count);
        Assert.AreEqual("api", list.Text("repos[0].name"));
    }

    [TestMethod]
    public async Task NewBuildsTheGroveSilentlyWithoutHerdrOrGh()
    {
        CliResult created = await RunCli("new", "t-90", "--repos", "api,web", "--json");

        Assert.AreEqual(0, created.ExitCode, created.StdErr);
        Assert.AreEqual("1", created.Text("schemaVersion"));
        Assert.IsFalse(created.Json["warnings"]!.AsArray().Any(w => System.Text.RegularExpressions.Regex.IsMatch(w?.ToString() ?? string.Empty, "gh|herdr")), created.StdOut);
        Assert.IsTrue(Directory.Exists(TreePath("t-90", "api")) && Directory.Exists(TreePath("t-90", "web")));
        Assert.AreEqual("t-90", Git(TreePath("t-90", "api"), "branch", "--show-current"));
    }

    [TestMethod]
    public async Task StatusRendersFromPlainGitWithoutHanging()
    {
        await RunCli("new", "t-90", "--repos", "api,web", "--json");

        Stopwatch clock = Stopwatch.StartNew();
        CliResult status = await RunCli("status", "--json");
        clock.Stop();

        Assert.AreEqual(0, status.ExitCode, status.StdErr);
        Assert.AreEqual("1", status.Text("schemaVersion"));
        Assert.AreEqual(1, status.Json["groves"]!.AsArray().Count);
        Assert.AreEqual("t-90", status.Text("groves[0].name"));
        Assert.AreEqual(2, status.Json["groves"]![0]!["trees"]!.AsArray().Count);
        Assert.IsTrue(status.Json["groves"]!.AsArray().SelectMany(g => g!["trees"]!.AsArray()).All(t => t!["pr"] is null), "PR state is null without gh");
        Assert.IsFalse(status.Json["warnings"]!.AsArray().Any(w => System.Text.RegularExpressions.Regex.IsMatch(w?.ToString() ?? string.Empty, "gh|herdr")), status.StdOut);
        Assert.IsTrue(clock.ElapsedMilliseconds < 2000, $"status took {clock.ElapsedMilliseconds} ms without gh; is it waiting on a provider?");
    }

    [TestMethod]
    public async Task PathStaysAPureFunction()
    {
        await RunCli("new", "t-90", "--repos", "api,web", "--json");

        Assert.AreEqual(GrovePath("t-90"), (await RunCli("path", "t-90")).StdOut.Trim());
        Assert.AreEqual(TreePath("t-90", "web"), (await RunCli("path", "t-90", "web")).StdOut.Trim());
    }

    [TestMethod]
    public async Task GoHandsTheWrapperItsResultFile()
    {
        await RunCli("new", "t-90", "--repos", "api,web", "--json");
        string resultFile = Path.Combine(Root, "go-result");

        Variables["ARB_RESULT_FILE"] = resultFile;

        CliResult go = await RunCli("go", "t-90");

        Assert.AreEqual(0, go.ExitCode, go.StdErr);
        Assert.AreEqual(GrovePath("t-90"), (await File.ReadAllTextAsync(resultFile)).Trim());
    }

    [TestMethod]
    public async Task PromptPrintsTheGroveSegment()
    {
        await RunCli("new", "t-90", "--repos", "api,web", "--json");

        CliResult prompt = await RunCliIn(TreePath("t-90", "api"), "prompt");

        Assert.AreEqual("t-90", prompt.StdOut.Trim());
    }

    [TestMethod]
    public async Task SyncFastForwardsEveryTree()
    {
        await RunCli("new", "t-90", "--repos", "api,web", "--json");

        CliResult sync = await RunCli("sync", "t-90", "--json");

        Assert.AreEqual(0, sync.ExitCode, sync.StdErr);
        Assert.AreEqual("1", sync.Text("schemaVersion"));
        Assert.AreEqual(0, sync.Json["diverged"]!.AsArray().Count);
        Assert.AreEqual(2, sync.Json["updated"]!.AsArray().Count);
    }

    [TestMethod]
    public async Task APruneDryRunRemovesNothing()
    {
        await RunCli("new", "t-90", "--repos", "api,web", "--json");

        CliResult prune = await RunCli("prune", "--json");

        Assert.AreEqual(0, prune.ExitCode, prune.StdErr);
        Assert.AreEqual("true", prune.Text("dryRun"));
        Assert.AreEqual(0, prune.Json["removed"]!.AsArray().Count);
        Assert.IsTrue(Directory.Exists(TreePath("t-90", "api")));
    }

    [TestMethod]
    public async Task OpenAndOpenHerdrDegradeToAGeneratedWorkspace()
    {
        await RunCli("new", "t-90", "--repos", "api,web", "--json");
        string configBefore = await File.ReadAllTextAsync(ConfigPath);

        CliResult open = await RunCli("open", "t-90", "--json");
        Assert.AreEqual(0, open.ExitCode, open.StdErr);
        Assert.AreEqual("true", open.Text("ok"));
        Assert.IsTrue(Warns(open, "No IDE found"), open.StdOut);
        Assert.IsTrue(File.Exists(Path.Combine(GrovePath("t-90"), "t-90.code-workspace")));
        Assert.AreEqual(configBefore, await File.ReadAllTextAsync(ConfigPath), "open must not remember an IDE it did not find");

        CliResult herdr = await RunCli("open", "t-90", "--herdr", "--json");
        Assert.AreEqual(0, herdr.ExitCode, herdr.StdErr);
        Assert.AreEqual("true", herdr.Text("ok"));
        Assert.IsTrue(Warns(herdr, "herdr is not installed or disabled"), herdr.StdOut);
        Assert.IsTrue(Warns(herdr, "No IDE found"), herdr.StdOut);
        Assert.AreEqual(configBefore, await File.ReadAllTextAsync(ConfigPath));
    }

    [TestMethod]
    public async Task DoctorReportsTheMissingOptionalToolsAsWarnings()
    {
        CliResult human = await RunCli("doctor");

        Assert.AreEqual(0, human.ExitCode, human.StdOut);
        StringAssert.Contains(human.StdErr, "Optional tool 'gh' is not installed");
        StringAssert.Contains(human.StdErr, "Optional tool 'herdr' is not installed");
        StringAssert.Contains(human.StdErr, "No known editor");

        CliResult json = await RunCli("doctor", "--json");
        Assert.AreEqual(0, json.ExitCode, json.StdErr);
        Assert.AreEqual("1", json.Text("schemaVersion"));
        StringAssert.Contains(json.Text("message"), "arb");
        Assert.IsTrue(Warns(json, "gh.*not installed"));
        Assert.IsTrue(Warns(json, "herdr.*not installed"));
        Assert.IsTrue(Warns(json, "No known editor"));
    }

    [TestMethod]
    public async Task TheExtensionSurfaceStaysGreenWithNoExtensions()
    {
        CliResult list = await RunCli("ext", "list", "--json");

        Assert.AreEqual(0, list.ExitCode, list.StdErr);
        Assert.AreEqual("1", list.Text("schemaVersion"));
        Assert.AreEqual(0, list.Json["extensions"]!.AsArray().Count);
    }

    private static bool Warns(CliResult result, string pattern)
        => result.Json["warnings"]!.AsArray().Any(w => System.Text.RegularExpressions.Regex.IsMatch(w?.ToString() ?? string.Empty, pattern));
}
