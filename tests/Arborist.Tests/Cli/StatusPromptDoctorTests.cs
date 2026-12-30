using System.Diagnostics;

using System.Text.Json.Nodes;

using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>status's JSON contract and speed (AC-S1/S2/S3), prompt (AC-S4), --summarize-cmd
/// (AC-A4), the agent skill (AC-A3), and doctor (AC-Q5). The startup budgets (AC-Q1, AC-S4)
/// are properties of the native binary, so they are asserted only when ARB names a published one.</summary>
[TestClass]
public sealed class StatusPromptDoctorTests : ForestTest
{
    private async Task ForestAsync(int groves, params string[] repos)
    {
        foreach (string repo in repos)
        {
            MakeRepo(repo);
            await RunCli("forest", "add", SourcePath(repo), "--json");
        }

        string list = string.Join(',', repos);
        for (int i = 1; i <= groves; i++)
        {
            await NewGrove("perf-" + i, list);
        }
    }

    [TestMethod]
    public async Task StatusJsonListsEveryGroveAndTreeWithTheirLiveGitState()
    {
        await ForestAsync(3, "repo-a", "repo-b");
        await NewGrove("t90", "repo-a,repo-b");

        CliResult status = await RunCli("status", "--json", "--offline");

        Assert.AreEqual(0, status.ExitCode, status.StdErr);
        Assert.AreEqual("1", status.Text("schemaVersion"));
        Assert.IsTrue(status.Json["groves"]!.AsArray().Count >= 3);
        JsonNode t90 = status.Json["groves"]!.AsArray().First(g => g?["name"]?.ToString() == "t90")!;
        JsonNode tree = t90["trees"]!.AsArray().First(t => t?["repo"]?.ToString() == "repo-a")!;
        Assert.AreEqual("t90", tree["branch"]!.ToString());
        Assert.IsNotNull(tree["ahead"]);
        Assert.IsNotNull(tree["behind"]);
        Assert.IsNotNull(tree["dirtyFiles"]);
        Assert.IsTrue(tree.AsObject().ContainsKey("pruneCandidate"), "the prune badge is always present, null when there is none");
    }

    [TestMethod]
    [TestCategory("Budget")]
    public async Task StatusRendersThirtyTreesQuickly()
    {
        await ForestAsync(10, "repo-a", "repo-b", "repo-c");

        Stopwatch clock = Stopwatch.StartNew();
        CliResult status = await RunCli("status", "--json", "--offline");
        clock.Stop();

        Assert.AreEqual(0, status.ExitCode, status.StdErr);
        Assert.IsTrue(status.Json["groves"]!.AsArray().Sum(g => g!["trees"]!.AsArray().Count) >= 30);
        Assert.IsTrue(clock.ElapsedMilliseconds < 1000, $"AC-S2: status took {clock.ElapsedMilliseconds} ms for 30 trees");
    }

    [TestMethod]
    public async Task PromptPrintsTheGroveSegmentInsideAGroveAndNothingOutside()
    {
        await ForestAsync(1, "repo-a");
        await NewGrove("t90", "repo-a");

        CliResult inside = await RunCliIn(GrovePath("t90"), "prompt");
        CliResult outside = await RunCliIn(Root, "prompt");

        Assert.AreEqual(0, inside.ExitCode, inside.StdErr);
        StringAssert.StartsWith(inside.StdOut.Trim(), "t90");
        Assert.AreEqual(string.Empty, outside.StdOut, "nothing is printed outside a grove");
    }

    [TestMethod]
    [TestCategory("Budget")]
    public async Task PromptStaysUnderTheBudgetOnThePublishedBinary()
    {
        if (PublishedBinary is null)
        {
            Assert.Inconclusive("AC-S4 is a property of the native binary; set ARB to a published arb to measure it.");
        }

        await ForestAsync(1, "repo-a", "repo-b");

        Stopwatch clock = Stopwatch.StartNew();
        CliResult prompt = await RunCliIn(GrovePath("perf-1"), "prompt");
        clock.Stop();

        StringAssert.StartsWith(prompt.StdOut.Trim(), "perf-1");
        Assert.IsTrue(clock.ElapsedMilliseconds < 50, $"AC-S4: prompt took {clock.ElapsedMilliseconds} ms");
    }

    [TestMethod]
    public async Task SummarizeCmdPipesTheStatusTextThroughACommand()
    {
        await ForestAsync(1, "repo-a");
        await NewGrove("sg1", "repo-a");

        CliResult summary = await RunCli("status", "sg1", "--summarize-cmd", "wc -l");

        Assert.AreEqual(0, summary.ExitCode, summary.StdErr);
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(summary.StdOut.Trim(), @"^\d+$"), "wc -l prints one number: " + summary.StdOut);
    }

    [TestMethod]
    public async Task SkillInstallAndDoctor()
    {

        CliResult skill = await RunCli("skill", "install", "--json");
        Assert.AreEqual(0, skill.ExitCode, skill.StdErr);
        string skills = Path.Combine(Home, ".claude", "skills", "arborist");
        Assert.IsTrue(File.Exists(Path.Combine(skills, "SKILL.md")) && File.Exists(Path.Combine(skills, "reference.md")));
        StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(skills, "SKILL.md")), "arb-version: 1.0.0");

        CliResult doctor = await RunCli("doctor", "--json");
        Assert.AreEqual("1", doctor.Text("schemaVersion"));
        StringAssert.Contains(doctor.Text("message"), "git version");
    }

    [TestMethod]
    [TestCategory("Budget")]
    public async Task ColdStartStaysUnderTheBudgetOnThePublishedBinary()
    {
        if (PublishedBinary is null)
        {
            Assert.Inconclusive("AC-Q1 is a property of the native binary; set ARB to a published arb to measure it.");
        }

        Stopwatch clock = Stopwatch.StartNew();
        CliResult prompt = await RunCli("prompt");
        clock.Stop();

        Assert.AreEqual(0, prompt.ExitCode, prompt.StdErr);
        Assert.IsTrue(clock.ElapsedMilliseconds < 100, $"AC-Q1: cold start took {clock.ElapsedMilliseconds} ms");
    }
}
