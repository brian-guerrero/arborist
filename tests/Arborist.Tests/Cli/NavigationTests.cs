using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>Resolving groves from keys, prefixes, and paths (AC-N1/N3/N4/N5/N7/N8/N10/N11/N12/N13).</summary>
[TestClass]
public sealed class NavigationTests : ForestTest
{
    private async Task ForestWithAsync(params string[] groves)
    {
        await AddRepos("repo-a");
        foreach (string grove in groves)
        {
            await NewGrove(grove, "repo-a");
        }
    }

    [TestMethod]
    public async Task PathResolvesKeysAndPathsFromAnywhere()
    {
        await ForestWithAsync("t90");

        CliResult normalized = await RunCli("path", "T-90");
        Assert.AreEqual(GrovePath("t90"), normalized.StdOut.Trim());
        Assert.AreEqual(string.Empty, normalized.StdErr, "a clean path prints nothing on stderr (AC-N1)");

        Assert.AreEqual(TreePath("t90", "repo-a"), (await RunCli("path", TreePath("t90", "repo-a"))).StdOut.Trim());
        Assert.AreEqual(TreePath("t90", "repo-a"), (await RunCliIn(TreePath("t90", "repo-a"), "path", ".")).StdOut.Trim());
        Assert.AreEqual(GrovePath("t90"), (await RunCliIn(TreePath("t90", "repo-a"), "path", "..")).StdOut.Trim());

        CliResult outside = await RunCliIn(Root, "path", "t90");
        Assert.AreEqual(GrovePath("t90"), outside.StdOut.Trim(), "resolution works outside any git repository (AC-N11)");

        CliResult digitRun = await RunCli("path", "t9");
        Assert.AreEqual(7, digitRun.ExitCode, "a digit run must match in full (AC-N8)");
    }

    [TestMethod]
    public async Task ResolutionWorksWithASymlinkedForestRoot()
    {
        await ForestWithAsync("t90");
        string link = Path.Combine(Root, "forest-link");
        Directory.CreateSymbolicLink(link, Forest);
        EditConfig("root = \"" + Forest.Replace('\\', '/') + "\"", "root = \"" + link.Replace('\\', '/') + "\"");

        string physical = (await RunCliIn(TreePath("t90", "repo-a"), "prompt")).StdOut.Trim();
        string throughLink = (await RunCliIn(Path.Combine(link, "t90", "repo-a"), "prompt")).StdOut.Trim();

        Assert.AreEqual("t90", physical);
        Assert.AreEqual("t90", throughLink);
    }

    [TestMethod]
    public async Task GoDashTogglesBetweenGroves()
    {
        await ForestWithAsync("t90", "t91");

        Assert.AreEqual(GrovePath("t90"), (await RunCli("go", "t90")).StdOut.Trim());
        Assert.AreEqual(GrovePath("t91"), (await RunCli("go", "t91")).StdOut.Trim());
        Assert.AreEqual(GrovePath("t90"), (await RunCli("go", "-")).StdOut.Trim(), "go - returns to the previous grove");
        Assert.AreEqual(GrovePath("t91"), (await RunCli("go", "-")).StdOut.Trim(), "go - toggles back");
    }

    [TestMethod]
    public async Task AUniquePrefixResolvesAndAnAmbiguousOneNamesTheCandidates()
    {
        await ForestWithAsync("fix-alpha", "fix-beta");

        Assert.AreEqual(GrovePath("fix-alpha"), (await RunCli("path", "fix-a")).StdOut.Trim());

        CliResult ambiguous = await RunCli("path", "fix", "--json");
        Assert.AreEqual(2, ambiguous.ExitCode);
        Assert.AreEqual("ambiguous-match", ambiguous.Text("error.code"));
        StringAssert.Contains(ambiguous.Text("error.message"), "fix-alpha, fix-beta");
    }

    [TestMethod]
    public async Task ShellInitScriptsIncludeCompletions()
    {

        foreach (string shell in new[] { "bash", "zsh", "fish", "pwsh" })
        {
            CliResult script = await RunCli("init", shell);
            Assert.AreEqual(0, script.ExitCode, shell);
            StringAssert.Contains(script.StdOut, "arb");
            Assert.IsTrue(
                script.StdOut.Contains("complete", StringComparison.Ordinal)
                || script.StdOut.Contains("compdef", StringComparison.Ordinal)
                || script.StdOut.Contains("Register-ArgumentCompleter", StringComparison.Ordinal),
                $"{shell} init has no completion");
        }
    }

    [TestMethod]
    public async Task RetitleRenamesTheFolderAndRegeneratesTheWorkspace()
    {
        await ForestWithAsync();
        EditConfig("folder_slug = false", "folder_slug = true");
        await RunCli("new", "n13", "Old Title", "--repos", "repo-a", "--json");
        await RunCli("open", "n13", "--dry-run", "--json");
        string oldWorkspace = Path.Combine(GrovePath("n13-Old-Title"), "n13-Old-Title.code-workspace");
        Assert.IsTrue(File.Exists(oldWorkspace));

        CliResult retitle = await RunCli("grove", "retitle", "n13", "New Title", "--json");

        Assert.IsTrue(retitle.Warns("IDE has the old folder open"), retitle.StdOut);
        string newWorkspace = Path.Combine(GrovePath("n13-New-Title"), "n13-New-Title.code-workspace");
        Assert.IsTrue(File.Exists(newWorkspace) && !File.Exists(oldWorkspace), "the workspace file moves with the folder");
        StringAssert.Contains(await File.ReadAllTextAsync(newWorkspace), TreePath("n13-New-Title", "repo-a"));
    }

    [TestMethod]
    public async Task FolderSlugNamesFoldersAndFillsTheBranchPattern()
    {
        await ForestWithAsync();
        EditConfig("folder_slug = false", "folder_slug = true");
        EditConfig("""branch_pattern = "{key}""", """branch_pattern = "{key}-{slug}""");

        CliResult created = await RunCli("new", "n10", "Retry Backoff", "--repos", "repo-a", "--json");

        Assert.AreEqual(0, created.ExitCode, created.StdErr);
        Assert.IsTrue(Directory.Exists(TreePath("n10-Retry-Backoff", "repo-a")));
        Assert.AreEqual("n10-Retry-Backoff", Git(TreePath("n10-Retry-Backoff", "repo-a"), "branch", "--show-current"), "a spaced slug is dashed in the branch");

        CliResult status = await RunCli("status", "n10", "--json", "--offline");
        Assert.AreEqual("Retry Backoff", status.Text("groves[0].slug"));
        Assert.AreEqual("n10-Retry-Backoff", status.Text("groves[0].trees[0].branch"));

        Assert.AreEqual("n10", (await RunCliIn(TreePath("n10-Retry-Backoff", "repo-a"), "prompt")).StdOut.Trim());
        Assert.AreEqual(GrovePath("n10-Retry-Backoff"), (await RunCli("path", "n10")).StdOut.Trim());
    }

    [TestMethod]
    public async Task ForestRebuildRecreatesTheStateFileFromDisk()
    {
        await ForestWithAsync("r1", "r2");
        string state = Path.Combine(ArboristHome, "forest.json");
        File.Delete(state);

        // The lost file took the repository list with it, so the worktrees cannot be matched
        // to repositories until they are registered again.
        CliResult lost = await RunCli("forest", "rebuild", "--json");
        Assert.AreEqual(0, lost.ExitCode, lost.StdErr);
        StringAssert.Contains(lost.Text("message"), "grove");
        Assert.IsTrue(new FileInfo(state).Length > 0, "forest.json is recreated");
        Assert.IsTrue(lost.Warns("unregistered repository"), lost.StdOut);

        await RunCli("forest", "add", SourcePath("repo-a"), "--json");
        CliResult rebuild = await RunCli("forest", "rebuild", "--json");

        Assert.AreEqual(0, rebuild.ExitCode, rebuild.StdErr);
        CliResult status = await RunCli("status", "--json", "--offline");
        CollectionAssert.AreEquivalent(new[] { "r1", "r2" }, status.Json["groves"]!.AsArray().Select(g => g!["name"]!.ToString()).ToArray());
    }
}
