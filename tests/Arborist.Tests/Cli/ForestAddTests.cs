using System.Diagnostics;

using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>AC-F1 (forest add) and the provider and duplicate rules on the same command.</summary>
[TestClass]
public sealed class ForestAddTests : ForestTest
{
    /// <summary>A local repository with one empty commit on a branch, as `git init` leaves it.</summary>
    private string InitRepo(string name, string branch)
    {
        string directory = Path.Combine(Root, name);
        Directory.CreateDirectory(directory);
        Git(directory, "init", "-q", "-b", branch);
        Git(directory, "-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-q", "--allow-empty", "-m", "init");
        return directory;
    }

    [TestMethod]
    public async Task RegistersACloneWithItsDefaultBranchAndProvider()
    {
        string bare = InitRepo("bare.git", "main");
        Git(bare, "config", "--bool", "core.bare", "true");
        string clone = Path.Combine(Root, "shared-lib");
        Git(Root, "clone", "-q", bare, clone);
        Git(clone, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");
        Git(clone, "remote", "set-url", "origin", "https://github.com/example/shared-lib.git");

        CliResult result = await RunCli("forest", "add", clone, "--json");

        Assert.AreEqual(0, result.ExitCode, result.StdErr);
        Assert.AreEqual("1", result.Text("schemaVersion"));
        Assert.AreEqual("true", result.Text("added"));
        Assert.AreEqual("shared-lib", result.Text("repo.name"));
        Assert.AreEqual("main", result.Text("repo.defaultBranch"));
        Assert.AreEqual("github", result.Text("repo.provider"));
        Assert.AreEqual(Path.GetFullPath(clone), result.Text("repo.path"));
        Assert.AreEqual(0, result.Json["warnings"]!.AsArray().Count);
        Assert.AreEqual(string.Empty, result.StdErr, "--json must not write to stderr");
    }

    [TestMethod]
    [TestCategory("Budget")]
    public async Task ALocalAddIsQuick()
    {
        string repo = InitRepo("shared-lib", "main");

        Stopwatch clock = Stopwatch.StartNew();
        CliResult result = await RunCli("forest", "add", repo, "--json");
        clock.Stop();

        Assert.AreEqual("true", result.Text("added"));
        Assert.IsTrue(clock.ElapsedMilliseconds < 2000, $"AC-F1: a local add took {clock.ElapsedMilliseconds} ms");
    }

    [TestMethod]
    public async Task DuplicateAddIsANoOpThatReportsTheExistingEntry()
    {
        string repo = InitRepo("shared-lib", "main");
        await RunCli("forest", "add", repo, "--json");
        string before = File.ReadAllText(Path.Combine(ArboristHome, "forest.json"));

        CliResult duplicate = await RunCli("forest", "add", repo, "--json");

        Assert.AreEqual(0, duplicate.ExitCode);
        Assert.AreEqual("false", duplicate.Text("added"));
        Assert.AreEqual("shared-lib", duplicate.Text("repo.name"));
        Assert.AreEqual(before, File.ReadAllText(Path.Combine(ArboristHome, "forest.json")));

        CliResult human = await RunCli("forest", "add", repo);
        Assert.AreEqual(string.Empty, human.StdOut, "human mode must not write to stdout");
        StringAssert.Contains(human.StdErr, "already registered");
    }

    [TestMethod]
    public async Task DefaultBranchIsDetectedWithoutOriginHead()
    {
        string repo = InitRepo("orders-api", "master");

        CliResult result = await RunCli("forest", "add", repo, "--json");

        Assert.AreEqual("true", result.Text("added"));
        Assert.AreEqual("orders-api", result.Text("repo.name"));
        Assert.AreEqual("master", result.Text("repo.defaultBranch"));
        Assert.AreEqual("none", result.Text("repo.provider"));
    }

    [TestMethod]
    public async Task ProvidersAreDetectedFromTheRemoteAndCanBeOverridden()
    {
        string billing = InitRepo("billing-api", "main");
        Git(billing, "remote", "add", "origin", "git@gitlab.com:team/billing-api.git");

        CliResult gitlab = await RunCli("forest", "add", billing, "--json");

        Assert.AreEqual("gitlab", gitlab.Text("repo.provider"));
        Assert.AreEqual("main", gitlab.Text("repo.defaultBranch"));

        string payments = InitRepo("payments-api", "main");
        Git(payments, "remote", "add", "origin", "https://dev.azure.com/acme/project/_git/payments-api");

        CliResult overridden = await RunCli("forest", "add", payments, "--json", "--name", "payments", "--provider", "none");

        Assert.AreEqual("payments", overridden.Text("repo.name"));
        Assert.AreEqual("none", overridden.Text("repo.provider"));
    }

    [TestMethod]
    public async Task AGitUrlIsRegisteredByDetectingItsDefaultBranch()
    {
        string bare = InitRepo("bare.git", "main");
        Git(bare, "config", "--bool", "core.bare", "true");
        string url = "file://" + bare;

        CliResult result = await RunCli("forest", "add", url, "--json");

        Assert.AreEqual("true", result.Text("added"));
        Assert.AreEqual("bare", result.Text("repo.name"));
        Assert.AreEqual("main", result.Text("repo.defaultBranch"));
        Assert.AreEqual(url, result.Text("repo.remote"));
        Assert.AreEqual("none", result.Text("repo.provider"));
    }

    [TestMethod]
    public async Task DryRunLeavesTheStateUntouched()
    {
        string state = Path.Combine(ArboristHome, "forest.json");
        string registered = InitRepo("registered-api", "main");
        await RunCli("forest", "add", registered, "--json");
        string before = File.ReadAllText(state);
        string repo = InitRepo("staging-api", "main");

        CliResult result = await RunCli("forest", "add", repo, "--json", "--dry-run");

        Assert.AreEqual(0, result.ExitCode, result.StdErr);
        Assert.AreEqual("false", result.Text("added"));
        Assert.AreEqual("staging-api", result.Text("repo.name"));
        Assert.AreEqual(before, File.ReadAllText(state));
    }

    [TestMethod]
    public async Task ErrorsKeepTheirExitCodesAndJsonShape()
    {
        string repo = InitRepo("orders-api", "main");

        CliResult notARepo = await RunCli("forest", "add", Path.Combine(Root, "not-a-repo"), "--json");
        Assert.AreEqual(7, notARepo.ExitCode);
        Assert.AreEqual("1", notARepo.Text("schemaVersion"));
        Assert.AreEqual("repo-missing", notARepo.Text("error.code"));
        Assert.IsTrue(notARepo.Text("error.hint") is { Length: > 0 });
        Assert.AreEqual(string.Empty, notARepo.StdErr, "an error with --json goes to stdout only");

        CliResult missingArgument = await RunCli("forest", "add", "--json");
        Assert.AreEqual(2, missingArgument.ExitCode);
        Assert.AreEqual("bad-usage", missingArgument.Text("error.code"));

        CliResult badProvider = await RunCli("forest", "add", repo, "--json", "--provider", "bogus");
        Assert.AreEqual(2, badProvider.ExitCode);
        Assert.AreEqual("bad-usage", badProvider.Text("error.code"));
    }

    [TestMethod]
    public async Task StateFallsBackToXdgConfigHomeWithoutArboristHome()
    {
        string repo = InitRepo(Path.Combine("xdg-repo", "demo"), "main");

        Variables["ARBORIST_HOME"] = null;
        Variables["XDG_CONFIG_HOME"] = Path.Combine(Root, "xdg");

        CliResult result = await RunCli("forest", "add", repo, "--json");

        Assert.AreEqual("true", result.Text("added"));
        Assert.AreEqual("demo", result.Text("repo.name"));
        Assert.IsTrue(File.Exists(Path.Combine(Root, "xdg", "arborist", "forest.json")));
    }
}
