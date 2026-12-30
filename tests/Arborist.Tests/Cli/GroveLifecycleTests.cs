using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>Grove creation and the rules around keys, repo lists, and tree removal (AC-F3,
/// AC-F5, AC-G1/G2/G4/G5, AC-N6/N9, AC-Q2).</summary>
[TestClass]
public sealed class GroveLifecycleTests : ForestTest
{
    [TestMethod]
    public async Task InitScansAndRegistersReposWithTheirProviders()
    {
        MakeRepo("repo-a", "https://github.com/acme/repo-a.git");
        MakeRepo("repo-b", "https://gitlab.com/acme/repo-b.git");
        MakeRepo("repo-c", "https://dev.azure.com/acme/repo-c/_git/repo-c");

        CliResult result = await RunCli("init", Src, "--yes", "--json");

        Assert.AreEqual(0, result.ExitCode, result.StdErr);
        Assert.AreEqual(3, result.Json["found"]!.AsArray().Count);
        Assert.AreEqual(3, result.Json["registered"]!.AsArray().Count);
        Assert.AreEqual("github", Provider(result, "repo-a"));
        Assert.AreEqual("gitlab", Provider(result, "repo-b"));
        Assert.AreEqual("azure", Provider(result, "repo-c"));
    }

    private static string? Provider(CliResult result, string repo)
        => result.Json["registered"]!.AsArray().FirstOrDefault(r => r?["name"]?.ToString() == repo)?["provider"]?.ToString();

    [TestMethod]
    public async Task InitWithoutATtyRefusesToPromptAndNamesYes()
    {
        MakeRepo("repo-a");

        CliResult result = await RunCli("init", Src);

        Assert.AreEqual(2, result.ExitCode);
        StringAssert.Contains(result.StdErr, "--yes");
    }

    [TestMethod]
    public async Task NewCreatesWorktreesOnTheGroveBranchFromTheDefaultBranch()
    {
        MakeRepo("repo-a");
        MakeRepo("repo-b");
        await RunCli("init", Src, "--yes", "--json");
        string main = Git(SourcePath("repo-a"), "rev-parse", "main");

        CliResult result = await RunCli("new", "t90", "Ticket 90", "--repos", "repo-a,repo-b", "--json");

        Assert.AreEqual(0, result.ExitCode, result.StdErr);
        Assert.AreEqual("1", result.Text("schemaVersion"));
        Assert.IsTrue(Directory.Exists(TreePath("t90", "repo-a")) && Directory.Exists(TreePath("t90", "repo-b")));
        Assert.AreEqual("t90", Git(TreePath("t90", "repo-a"), "branch", "--show-current"));
        Assert.AreEqual(main, Git(TreePath("t90", "repo-a"), "rev-parse", "HEAD"));
    }

    [TestMethod]
    public async Task DuplicateAndNormalizedDuplicateKeysExit3()
    {
        await AddRepos("repo-a");
        await RunCli("new", "t90", "--repos", "repo-a", "--json");

        CliResult duplicate = await RunCli("new", "t90", "Again", "--repos", "repo-a", "--json");
        CliResult normalized = await RunCli("new", "T-090", "--repos", "repo-a", "--json");

        Assert.AreEqual(3, duplicate.ExitCode);
        Assert.AreEqual("grove-exists", duplicate.Text("error.code"));
        Assert.AreEqual(3, normalized.ExitCode, "T-090 normalizes to the same key as t90");
    }

    [TestMethod]
    public async Task InvalidKeysAreRefusedBeforeAnythingIsCreated()
    {
        await AddRepos("repo-a");

        CliResult space = await RunCli("new", "bad key", "--repos", "repo-a", "--json");
        CliResult slash = await RunCli("new", "x/y", "--repos", "repo-a", "--json");
        CliResult fullCharset = await RunCli("new", "feat.fix_retry-2", "--repos", "repo-a", "--json");

        Assert.AreEqual(2, space.ExitCode);
        Assert.AreEqual("bad-usage", space.Text("error.code"));
        StringAssert.Contains(space.Text("error.message"), "letters, digits");
        Assert.AreEqual(2, slash.ExitCode);
        Assert.IsFalse(Directory.Exists(GrovePath("bad key")) || Directory.Exists(GrovePath("x")));
        Assert.AreEqual(0, fullCharset.ExitCode, fullCharset.StdErr);
        Assert.IsTrue(Directory.Exists(TreePath("feat.fix_retry-2", "repo-a")));
    }

    [TestMethod]
    public async Task FailedNewLeavesNoFolderOrWorktreeBehind()
    {
        await AddRepos("repo-a");

        CliResult result = await RunCli("new", "rollback", "--repos", "repo-a,does-not-exist", "--json");

        Assert.AreEqual(7, result.ExitCode);
        Assert.IsFalse(Directory.Exists(GrovePath("rollback")));
    }

    [TestMethod]
    public async Task AShellSplitReposListIsRefusedWithTheOneArgumentForm()
    {
        await AddRepos("repo-a", "repo-b");

        CliResult split = await RunCli("new", "split", "--repos", "repo-a,", "repo-b", "--json");
        CliResult quoted = await RunCli("new", "spaced", "--repos", "repo-a, repo-b", "--json");

        Assert.AreEqual(2, split.ExitCode);
        Assert.AreEqual("bad-usage", split.Text("error.code"));
        StringAssert.Contains(split.Text("error.message"), "--repos repo-a,repo-b");
        Assert.IsFalse(Directory.Exists(GrovePath("split")));
        Assert.AreEqual(0, quoted.ExitCode, quoted.StdErr);
        Assert.IsTrue(Directory.Exists(TreePath("spaced", "repo-a")) && Directory.Exists(TreePath("spaced", "repo-b")));
    }

    [TestMethod]
    public async Task GroveAddAndRemoveTreeAndADirtyTreeIsRefusedUnlessForced()
    {
        await AddRepos("repo-a", "repo-b");
        await RunCli("new", "solo", "--repos", "repo-a", "--json");

        await RunCli("grove", "add", "solo", "repo-b", "--json");
        Assert.IsTrue(Directory.Exists(TreePath("solo", "repo-b")));
        await RunCli("grove", "remove", "solo", "repo-b", "--json");
        Assert.IsFalse(Directory.Exists(TreePath("solo", "repo-b")));

        File.AppendAllText(Path.Combine(TreePath("solo", "repo-a"), "README.md"), "dirty" + Environment.NewLine);
        CliResult refused = await RunCli("grove", "remove", "solo", "repo-a", "--json");
        Assert.AreEqual(4, refused.ExitCode);
        Assert.AreEqual("dirty-tree", refused.Text("error.code"));

        await RunCli("grove", "remove", "solo", "repo-a", "--force", "--json");
        Assert.IsFalse(Directory.Exists(TreePath("solo", "repo-a")));
    }

    [TestMethod]
    public async Task StatusReportsARegisteredRepositoryThatIsMissing()
    {
        await AddRepos("repo-a", "repo-c");
        string moved = SourcePath("repo-c-moved");
        Directory.Move(SourcePath("repo-c"), moved);

        CliResult result = await RunCli("status", "--json", "--offline");

        Assert.AreEqual(0, result.ExitCode, result.StdErr);
        Assert.IsTrue(result.Warns("Registered repository 'repo-c' is missing"), result.StdOut);
        Directory.Move(moved, SourcePath("repo-c"));
    }
}
