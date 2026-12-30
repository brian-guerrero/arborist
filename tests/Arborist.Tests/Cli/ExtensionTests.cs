using System.Text.RegularExpressions;

using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>The extension system (AC-X1..X11): manifests with hooks and commands, the hook
/// environment, blocking and slow hooks, trust for forest extensions, and that read-only
/// commands and disabled extensions never run anything. The sample extensions are sh scripts,
/// so this suite runs on POSIX only.</summary>
[TestClass]
public sealed class ExtensionTests : ForestTest
{
    private string _recorderEvents = null!;

    [TestInitialize]
    public void Initialize()
    {
        WriteConfig(extra: """

            [extensions.recorder]
            ticket_url = "https://example.test/PROJ-1"
            """);
        MakeRepo("repo-a");
        _recorderEvents = Path.Combine(ArboristHome, "extensions-state", "recorder", "events.log");
    }

    private const string RecorderManifest = """
        schema_version = 1
        id = "recorder"
        name = "Event recorder"
        version = "0.2.0"
        min_arb_version = "0.1.0"

        [[hooks]]
        on = "forest.repo-added"
        run = ["./record.sh"]

        [[hooks]]
        on = "grove.creating"
        run = ["./record.sh"]

        [[hooks]]
        on = "grove.created"
        run = ["./record.sh"]

        [[hooks]]
        on = "grove.opened"
        run = ["./record.sh"]

        [[hooks]]
        on = "grove.synced"
        run = ["./record.sh"]

        [[hooks]]
        on = "grove.retitled"
        run = ["./record.sh"]

        [[hooks]]
        on = "grove.pruning"
        run = ["./record.sh"]

        [[hooks]]
        on = "grove.pruned"
        run = ["./record.sh"]

        [[commands]]
        name = "log"
        title = "Record one command event"
        run = ["./record.sh"]
        """;

    private const string RecorderScript = """
        #!/usr/bin/env bash
        set -u
        mkdir -p "${ARB_EXT_STATE_DIR}"
        echo "event=${ARB_EVENT:-} ext=${ARB_EXT_ID:-} grove=${ARB_GROVE_KEY:-} forest=${ARB_FOREST_ROOT:-} cwd=$PWD" >> "${ARB_EXT_STATE_DIR}/events.log"
        echo "json=${ARB_CONTEXT_JSON:-}" >> "${ARB_EXT_STATE_DIR}/events.log"
        """;

    /// <summary>Writes an extension folder and returns its path.</summary>
    private string WriteExtension(string name, string manifest, string fileName, string script)
    {
        string directory = Path.Combine(Root, "ext", name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "arborist-extension.toml"), manifest);
        string scriptPath = Path.Combine(directory, fileName);
        File.WriteAllText(scriptPath, script);
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return directory;
    }

    private async Task RegisterAsync()
        => await RunCli("forest", "add", SourcePath("repo-a"), "--json");

    private string InstallRecorder()
        => WriteExtension("recorder", RecorderManifest, "record.sh", RecorderScript);

    /// <summary>Registers the repository and installs the recorder, which is the order every
    /// test but the hook-environment one needs.</summary>
    private async Task<string> RegisterAndInstallRecorderAsync()
    {
        await RegisterAsync();
        string directory = InstallRecorder();
        await RunCli("ext", "install", directory, "--yes");
        return directory;
    }

    private string[] Events()
        => File.Exists(_recorderEvents)
            ? File.ReadAllLines(_recorderEvents).Where(l => l.StartsWith("event=", StringComparison.Ordinal)).ToArray()
            : [];

    private string LastJson()
        => File.Exists(_recorderEvents)
            ? File.ReadAllLines(_recorderEvents).Last(l => l.StartsWith("json=", StringComparison.Ordinal))["json=".Length..]
            : string.Empty;

    [TestMethod]
    public async Task InstallShowsHooksAndCommandsAndNeedsYesWithoutATty()
    {
        string directory = WriteExtension("recorder", RecorderManifest, "record.sh", RecorderScript);

        CliResult refused = await RunCli("ext", "install", directory);
        StringAssert.Contains(refused.StdErr, "--yes");
        Assert.AreEqual(2, refused.ExitCode);

        CliResult installed = await RunCli("ext", "install", directory, "--yes");

        Assert.AreEqual(0, installed.ExitCode, installed.StdErr);
        StringAssert.Contains(installed.StdOut + installed.StdErr, "grove.created -> ./record.sh");
        StringAssert.Contains(installed.StdOut + installed.StdErr, "log: Record one command event");
        StringAssert.Contains(installed.StdOut + installed.StdErr, "Installed extension recorder 0.2.0");
        Assert.AreEqual(UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(ArboristHome, "extensions", "recorder", "record.sh")) & UnixFileMode.UserExecute, "the installed script is executable (AC-X2)");
    }

    [TestMethod]
    public async Task ExtListReportsVersionSourceEnabledAndTrust()
    {
        await RegisterAsync();
        string directory = InstallRecorder();
        await RunCli("ext", "install", directory, "--yes");

        CliResult list = await RunCli("ext", "list", "--json");

        Assert.AreEqual("1", list.Text("schemaVersion"));
        Assert.AreEqual("recorder", list.Text("extensions[0].id"));
        Assert.AreEqual("0.2.0", list.Text("extensions[0].version"));
        Assert.AreEqual("true", list.Text("extensions[0].enabled"));
        Assert.AreEqual("trusted", list.Text("extensions[0].trust"));
        Assert.AreEqual(directory, list.Text("extensions[0].source"));
    }

    [TestMethod]
    public async Task HooksRunWithTheDocumentedEnvironment()
    {
        await RunCli("ext", "install", InstallRecorder(), "--yes");
        await RegisterAsync();

        CliResult created = await RunCli("new", "t1", "--repos", "repo-a", "--json");

        Assert.AreEqual(0, created.ExitCode, created.StdErr);
        string[] events = Events();
        string extensionDirectory = Path.Combine(ArboristHome, "extensions", "recorder");
        Assert.IsTrue(events.Any(e => e.StartsWith("event=forest.repo-added ext=recorder", StringComparison.Ordinal) && e.EndsWith("cwd=" + extensionDirectory, StringComparison.Ordinal)), "repo-added event: " + string.Join(" | ", events));
        string expected = $"event=grove.created ext=recorder grove=t1 forest={Forest} cwd=" + Path.Combine(ArboristHome, "extensions", "recorder");
        CollectionAssert.Contains(events, expected);
        CollectionAssert.Contains(events, expected.Replace("grove.created", "grove.creating", StringComparison.Ordinal));
        string json = LastJson();
        StringAssert.Contains(json, "\"forestRoot\"");
        StringAssert.Contains(json, "\"key\":\"t1\"");
        StringAssert.Contains(json, "\"repository\":\"repo-a\"");
        StringAssert.Contains(json, "\"branch\":\"t1\"");
        StringAssert.Contains(json, "\"ticket_url\":\"https://example.test/PROJ-1\"");
    }

    [TestMethod]
    public async Task GroveMetaIsStoredInsideTheGroveFolder()
    {
        await RegisterAndInstallRecorderAsync();
        await RunCli("new", "t1", "--repos", "repo-a", "--json");

        await RunCli("grove", "meta", "set", "t1", "ticket", "https://example.test/PROJ-9", "--json");

        Assert.IsTrue(File.Exists(Path.Combine(GrovePath("t1"), ".arborist", "meta.json")));
        Assert.AreEqual("https://example.test/PROJ-9", (await RunCli("grove", "meta", "get", "t1", "ticket", "--json")).Text("value"));
    }

    [TestMethod]
    public async Task XRunsACommandWithAGroveOrFromInsideOne()
    {
        await RegisterAndInstallRecorderAsync();
        await RunCli("new", "t1", "--repos", "repo-a", "--json");

        int before = Events().Length;
        await RunCliIn(Root, "x", "recorder", "log", "--grove", "t1");
        Assert.AreEqual(before + 1, Events().Length);
        StringAssert.Contains(Events()[^1], "event=command.log ext=recorder grove=t1");

        await RunCliIn(TreePath("t1", "repo-a"), "x", "recorder", "log");
        StringAssert.Contains(Events()[^1], "event=command.log ext=recorder grove=t1");
    }

    /// <summary>An extension with one command, `new`, that runs the script.</summary>
    private async Task InstallIssuesAsync(string script)
    {
        string directory = WriteExtension("issues", """
            schema_version = 1
            id = "issues"
            name = "Issues"
            version = "0.1.0"

            [[commands]]
            name = "new"
            title = "Start a grove from an issue"
            run = ["./new.sh", "fixed"]
            """, "new.sh", "#!/usr/bin/env bash\n" + script + "\n");
        CliResult installed = await RunCli("ext", "install", directory, "--yes");
        Assert.AreEqual(0, installed.ExitCode, installed.Output);
    }

    [TestMethod]
    public async Task XPassesEverythingAfterTheCommandThroughUntouched()
    {
        await InstallIssuesAsync("printf '[%s]' \"$@\"");

        CliResult result = await RunCli(
            "x", "issues", "new", "T-90", "--provider=jira", "--unknown", "two words", "", "--json", "--help", "-h", "--name", "--", "--grove", "none");

        Assert.AreEqual(0, result.ExitCode, result.Output);
        Assert.AreEqual("[fixed][T-90][--provider=jira][--unknown][two words][][--json][--help][-h][--name][--][--grove][none]", result.StdOut);
        Assert.AreEqual(string.Empty, result.StdErr);
    }

    [TestMethod]
    public async Task XReadsGroveOnEitherSideOfTheCommandAndTakesItsOwnOptionsBeforeIt()
    {
        await AddGroveAsync();
        await InstallIssuesAsync("printf '%s' \"grove=$ARB_GROVE_KEY\"; printf '[%s]' \"$@\"");

        Assert.AreEqual("grove=t1[fixed][T-90]", (await RunCli("--json", "x", "--grove", "t1", "issues", "new", "T-90")).StdOut);
        Assert.AreEqual("grove=t1[fixed][T-90][--grove][t1]", (await RunCli("x", "issues", "new", "T-90", "--grove", "t1")).StdOut);
        Assert.AreEqual("grove=t1[fixed][--grove=t1]", (await RunCli("x", "issues", "new", "--grove=t1")).StdOut);

        CliResult missing = await RunCli("--json", "x", "issues", "nope");
        Assert.AreEqual(7, missing.ExitCode);
        Assert.AreEqual("ext-not-found", missing.Text("error.code"));
    }

    private async Task AddGroveAsync()
    {
        await RegisterAsync();
        await NewGrove("t1");
    }

    [TestMethod]
    public async Task XReturnsTheCommandsExitCodeAndAllItsOutput()
    {
        await InstallIssuesAsync("echo out1; echo out2; echo err1 >&2; echo err2 >&2; exit 42");

        CliResult result = await RunCli("x", "issues", "new");

        Assert.AreEqual(42, result.ExitCode);
        Assert.AreEqual("out1\nout2\n", result.StdOut);
        Assert.AreEqual("err1\nerr2\n", result.StdErr);
    }

    [TestMethod]
    public async Task XReportsACommandThatCannotStart()
    {
        await InstallIssuesAsync("exit 0");
        string script = Path.Combine(ArboristHome, "extensions", "issues", "new.sh");
        await File.WriteAllTextAsync(script, "#!/no/such/interpreter\n");
        await RunCli("ext", "trust", "issues");

        CliResult result = await RunCli("--json", "x", "issues", "new");

        Assert.AreEqual(1, result.ExitCode, result.Output);
        Assert.AreEqual("ext-failed", result.Text("error.code"));
    }

    [TestMethod]
    public async Task XGivesTheCommandTheTerminalAndCtrlC()
    {
        // The command handles Ctrl+C itself, so arb must neither die first nor lose its exit code.
        await InstallIssuesAsync("""
            [ -t 0 ] && [ -t 1 ] && [ -t 2 ] && echo ALL-TTY
            trap 'echo INTERRUPTED; exit 5' INT
            read -r -p 'Title? ' title
            echo "TITLE:$title"
            read -r -p 'Wait? ' wait
            """);
        using TerminalSession terminal = OpenTerminal("trap : INT; arb x issues new; echo X-EXIT:$?");

        await terminal.WaitFor("Title? ");
        terminal.Type("hello\r");
        await terminal.WaitFor("Wait? ");
        terminal.Type("\u0003");
        string output = await terminal.Finish();

        StringAssert.Contains(output, "ALL-TTY");
        StringAssert.Contains(output, "TITLE:hello");
        StringAssert.Contains(output, "INTERRUPTED");
        StringAssert.Contains(output, "X-EXIT:5");
    }

    [TestMethod]
    public async Task ReadOnlyCommandsNeverRunExtensions()
    {
        await RegisterAndInstallRecorderAsync();
        await RunCli("new", "t1", "--repos", "repo-a", "--json");
        int before = Events().Length;

        await RunCli("status", "--offline", "--json");
        await RunCli("path", "t1");
        await RunCli("prompt");
        await RunCli("forest", "list", "--json");

        Assert.AreEqual(before, Events().Length);
    }

    [TestMethod]
    public async Task ABlockingHookAbortsAndOtherFailuresOnlyWarn()
    {
        string blocker = WriteExtension("blocker", """

            schema_version = 1
            id = "blocker"
            name = "Blocks grove creation"
            version = "0.1.0"

            [[hooks]]
            on = "grove.creating"
            run = ["./deny.sh"]

            [[hooks]]
            on = "grove.created"
            run = ["./fail.sh"]
            """, "deny.sh", "#!/usr/bin/env bash\necho \"creation denied by policy\" >&2\nexit 1\n");
        File.WriteAllText(Path.Combine(blocker, "fail.sh"), "#!/usr/bin/env bash\necho \"created hook failed harmlessly\" >&2\nexit 1\n");
        File.SetUnixFileMode(Path.Combine(blocker, "fail.sh"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await RegisterAsync();
        await RunCli("ext", "install", blocker, "--yes");

        CliResult blocked = await RunCli("new", "blocked", "--repos", "repo-a", "--json");

        Assert.AreEqual(4, blocked.ExitCode);
        Assert.AreEqual("extension-blocked", blocked.Text("error.code"));
        Assert.IsFalse(Directory.Exists(GrovePath("blocked")));

        await RunCli("ext", "disable", "blocker", "--json");
        string flaky = WriteExtension("flaky", """

            schema_version = 1
            id = "flaky"
            name = "Fails after creation"
            version = "0.1.0"

            [[hooks]]
            on = "grove.created"
            run = ["./fail.sh"]
            """, "fail.sh", "#!/usr/bin/env bash\necho \"non-blocking failure\" >&2\nexit 1\n");
        await RunCli("ext", "install", flaky, "--yes");

        CliResult warned = await RunCli("new", "flaky-grove", "--repos", "repo-a", "--json");

        Assert.IsTrue(warned.Json["warnings"]!.AsArray().Any(w => w?.ToString().Contains("flaky", StringComparison.Ordinal) == true && w.ToString().Contains("exited with 1", StringComparison.Ordinal)), warned.StdOut);
        Assert.IsTrue(Directory.Exists(TreePath("flaky-grove", "repo-a")));
    }

    [TestMethod]
    public async Task ASlowHookIsStoppedAfterItsTimeout()
    {
        string slow = WriteExtension("slow", """

            schema_version = 1
            id = "slow"
            name = "Runs too long"
            version = "0.1.0"

            [[hooks]]
            on = "grove.created"
            run = ["./slow.sh"]
            timeout_seconds = 1
            """, "slow.sh", "#!/usr/bin/env bash\nsleep 5\n");
        await RegisterAsync();
        await RunCli("ext", "install", slow, "--yes");

        DateTimeOffset start = DateTimeOffset.UtcNow;
        CliResult result = await RunCli("new", "slow-grove", "--repos", "repo-a", "--json");
        TimeSpan elapsed = DateTimeOffset.UtcNow - start;

        Assert.IsTrue(result.Json["warnings"]!.AsArray().Any(w => w?.ToString().Contains("slow", StringComparison.Ordinal) == true && w.ToString().Contains("stopped after 1s", StringComparison.Ordinal)), result.StdOut);
        Assert.IsTrue(elapsed < TimeSpan.FromSeconds(4), $"the hook was not stopped (took {elapsed.TotalSeconds:F1}s)");
        Assert.IsTrue(Directory.Exists(TreePath("slow-grove", "repo-a")));
    }

    [TestMethod]
    public async Task ForestExtensionsNeedTrustAndAChangeNeedsRetrust()
    {
        string shared = Path.Combine(Forest, "shared-ext");
        Directory.CreateDirectory(shared);
        string manifest = RecorderManifest.Replace("id = \"recorder\"", "id = \"shared\"", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(shared, "arborist-extension.toml"), manifest);
        string script = Path.Combine(shared, "record.sh");
        File.WriteAllText(script, "#!/usr/bin/env bash\nset -u\nmkdir -p \"${ARB_EXT_STATE_DIR}\"\necho \"event=${ARB_EVENT:-} ext=${ARB_EXT_ID:-}\" >> \"${ARB_EXT_STATE_DIR}/events.log\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await RegisterAsync();
        await RunCli("ext", "install", shared, "--yes");
        string sharedEvents = Path.Combine(ArboristHome, "extensions-state", "shared", "events.log");
        async Task<string> Trust() => (await RunCli("ext", "list", "--json")).Json["extensions"]!.AsArray().First(e => e?["id"]?.ToString() == "shared")!["trust"]!.ToString();
        int Count() => File.Exists(sharedEvents) ? File.ReadAllLines(sharedEvents).Count(l => l.StartsWith("event=", StringComparison.Ordinal)) : 0;

        Assert.AreEqual("untrusted", await Trust());
        await RunCli("new", "untrusted-grove", "--repos", "repo-a", "--json");
        Assert.AreEqual(0, Count(), "an untrusted extension must not run");

        await RunCli("ext", "trust", "shared", "--json");
        Assert.AreEqual("trusted", await Trust());
        await RunCli("new", "trusted-grove", "--repos", "repo-a", "--json");
        Assert.IsTrue(File.Exists(sharedEvents) && File.ReadAllLines(sharedEvents).Any(l => l.Contains("event=grove.created ext=shared", StringComparison.Ordinal)), "a trusted extension runs");

        string installedScript = Path.Combine(ArboristHome, "extensions", "shared", "record.sh");
        File.SetUnixFileMode(installedScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.AppendAllText(installedScript, "# changed" + Environment.NewLine);
        Assert.AreEqual("changed", await Trust());
        int before = Count();
        await RunCli("new", "changed-grove", "--repos", "repo-a", "--json");
        Assert.AreEqual(before, Count(), "a changed extension does not run until trusted again");
    }

    [TestMethod]
    public async Task ExtListWarnsWhenAnExtensionNeedsANewerArb()
    {
        string future = WriteExtension("future", """

            schema_version = 1
            id = "future"
            name = "Needs a future arb"
            version = "0.1.0"
            min_arb_version = "999.0.0"

            [[hooks]]
            on = "grove.created"
            run = ["./no-op.sh"]
            """, "no-op.sh", "#!/usr/bin/env bash\n");
        await RunCli("ext", "install", future, "--yes");

        CliResult list = await RunCli("ext", "list", "--json");

        Assert.IsTrue(list.Json["warnings"]!.AsArray().Any(w => w?.ToString().Contains("future", StringComparison.Ordinal) == true && w.ToString().Contains("needs arb 999.0.0", StringComparison.Ordinal)), list.StdOut);
        Assert.AreEqual("999.0.0", list.Json["extensions"]!.AsArray().First(e => e?["id"]?.ToString() == "future")!["needsArbVersion"]!.ToString());
    }

    [TestMethod]
    public async Task WithEveryExtensionDisabledTheCoreCommandsStillWork()
    {
        await RegisterAndInstallRecorderAsync();
        await RunCli("ext", "disable", "recorder", "--json");
        int before = Events().Length;

        CliResult created = await RunCli("new", "plain", "--repos", "repo-a", "--json");
        CliResult status = await RunCli("status", "plain", "--offline", "--json");
        CliResult path = await RunCli("path", "plain");
        CliResult sync = await RunCli("sync", "plain", "--json");
        CliResult prompt = await RunCliIn(TreePath("plain", "repo-a"), "prompt");
        CliResult prune = await RunCli("prune", "--json");
        CliResult doctor = await RunCli("doctor", "--json");

        foreach (CliResult result in new[] { created, status, path, sync, prompt, prune, doctor })
        {
            Assert.AreEqual(0, result.ExitCode, result.StdErr);
        }

        Assert.AreEqual(before, Events().Length, "a disabled extension must not run");
    }

    [TestMethod]
    public async Task RetitleOpenAndSyncFireTheirEvents()
    {
        await RegisterAndInstallRecorderAsync();
        await RunCli("new", "plain", "--repos", "repo-a", "--json");

        await RunCli("grove", "retitle", "plain", "Plain Title", "--json");
        StringAssert.Contains(Events()[^1], "event=grove.retitled ext=recorder grove=plain");
        await RunCli("open", "plain", "--ide", "true", "--json");
        StringAssert.Contains(Events()[^1], "event=grove.opened ext=recorder grove=plain");
        await RunCli("sync", "plain", "--json");
        StringAssert.Contains(Events()[^1], "event=grove.synced ext=recorder grove=plain");
    }

    [TestMethod]
    public async Task PruningAndPrunedEventsFire()
    {
        await RegisterAndInstallRecorderAsync();
        await RunCli("new", "gone", "--repos", "repo-a", "--json");
        MergeGroveIntoMain("gone", "repo-a");

        await RunCli("prune", "--apply", "--yes", "--json");

        string[] events = Events();
        Assert.IsTrue(events.Any(e => Regex.IsMatch(e, @"event=grove\.pruning ext=recorder grove=(gone|)")), "pruning event: " + string.Join(" | ", events));
        Assert.IsTrue(events.Any(e => e.StartsWith("event=grove.pruned ext=recorder", StringComparison.Ordinal)), "pruned event: " + string.Join(" | ", events));
    }
}
