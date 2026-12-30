using Arborist.Tests.Support;

namespace Arborist.Tests.Cli;

/// <summary>The shell wrapper protocol (AC-N2, AC-N5): `arb go` and `arb cd` with no argument
/// open the picker through the wrapper and the shell cds to the pick, because the wrapper reads
/// the result from ARB_RESULT_FILE instead of capturing stdout; an explicit grove stays
/// non-interactive; a caller's own command substitution never opens a view (AC-A1); and doctor
/// recognizes an integration that predates the protocol.</summary>
[TestClass]
public sealed class ShellIntegrationTests : ForestTest
{
    [TestInitialize]
    public async Task Initialize()
    {
        await AddRepos("repo-a");
        foreach (string grove in new[] { "g1", "g2" })
        {
            Assert.AreEqual(0, (await RunCli("new", grove, "--repos", "repo-a", "--json")).ExitCode);
        }
    }

    /// <summary>Runs a bash snippet with the wrapper evaluated, pressing Enter in the picker when
    /// <paramref name="pick"/> is set.</summary>
    private async Task<string> InBash(string snippet, bool pick)
    {
        using TerminalSession terminal = OpenTerminal($"eval \"$(arb init bash)\"; {snippet}");
        if (pick)
        {
            await terminal.WaitFor("Select a grove");
            terminal.Type("\r");
        }

        return await terminal.Finish();
    }

    [TestMethod]
    public async Task GoWithNoArgumentOpensThePickerThroughTheWrapperAndTheShellCds()
    {
        string output = await InBash("arb go; echo WRAPPED-PWD:$PWD", pick: true);

        StringAssert.Contains(output, "Select a grove");
        StringAssert.Contains(output, "WRAPPED-PWD:" + GrovePath("g1"));
    }

    [TestMethod]
    public async Task CdWithNoArgumentOpensThePickerTheSameWay()
    {
        string output = await InBash("arb cd; echo CD-PWD:$PWD", pick: true);

        StringAssert.Contains(output, "Select a grove");
        StringAssert.Contains(output, "CD-PWD:" + GrovePath("g1"));
    }

    [TestMethod]
    public async Task GoWithAGroveStaysNonInteractive()
    {
        string output = await InBash("arb go g2; echo DIRECT-PWD:$PWD", pick: false);

        Assert.IsFalse(output.Contains("Select a grove", StringComparison.Ordinal), output);
        StringAssert.Contains(output, "DIRECT-PWD:" + GrovePath("g2"));
    }

    [TestMethod]
    public async Task GoDashTogglesToThePreviousGrove()
    {
        string output = await InBash("arb go g1 >/dev/null; arb go g2 >/dev/null; arb go -; echo TOGGLE-PWD:$PWD", pick: false);

        StringAssert.Contains(output, "TOGGLE-PWD:" + GrovePath("g1"));
    }

    [TestMethod]
    public async Task ACallersOwnCommandSubstitutionStaysNonInteractive()
    {
        string output = await InBash("out=$(arb go); echo CAPTURE-EXIT:$? OUT:[$out]", pick: false);

        Assert.IsFalse(output.Contains("Select a grove", StringComparison.Ordinal), output);
        StringAssert.Contains(output, "CAPTURE-EXIT:2 OUT:[]");
    }

    [TestMethod]
    public async Task DoctorRecognizesAnIntegrationThatPredatesTheResultFileProtocol()
    {
        string bashrc = Path.Combine(Home, ".bashrc");
        await File.WriteAllTextAsync(
            bashrc,
            """

            # arborist shell integration for bash (arb init bash)
            arb() {
                if [ "$1" = "go" ]; then
                    local __arb_dir
                    __arb_dir="$(command arb go "${@:2}")" || return $?
                    builtin cd "$__arb_dir" || return $?
                else
                    command arb "$@"
                fi
            }
            """);

        CliResult stale = await RunCli("doctor");
        StringAssert.Contains(stale.StdErr, "older arb");

        await File.AppendAllTextAsync(bashrc, (await RunCli("init", "bash")).StdOut);
        CliResult current = await RunCli("doctor");

        Assert.IsFalse(current.StdErr.Contains("older arb", StringComparison.Ordinal), current.StdErr);
        Assert.IsFalse(current.StdErr.Contains("Shell integration for bash was not found", StringComparison.Ordinal), current.StdErr);
    }

    /// <summary>Runs a shell with arb on PATH; skips the test where the shell is not installed.</summary>
    private async Task<string[]> Complete(string shell, params string[] args)
    {
        if (!Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, shell))))
        {
            Assert.Inconclusive(shell + " is not installed.");
        }

        InstallArb();
        CliResult result = await Execute(Root, shell, args);
        Assert.AreEqual(0, result.ExitCode, result.Output);
        Assert.AreEqual(string.Empty, result.StdErr);
        return result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>What bash offers for the last word, asked the way readline asks.</summary>
    private Task<string[]> CompleteBash(params string[] words)
        => Complete("bash", ["--norc", "-c", """
            eval "$(arb init bash)"
            COMP_WORDS=("$@"); COMP_CWORD=$(($# - 1))
            _arb_complete
            printf '%s\n' "${COMPREPLY[@]}"
            """, "bash", .. words]);

    private async Task AddTwoRepoGrove()
    {
        await AddRepos("repo-b");
        await NewGrove("both", "repo-a,repo-b");
    }

    [TestMethod]
    public async Task BashCompletesEveryGroveAndRepository()
    {
        await AddTwoRepoGrove();

        CollectionAssert.AreEquivalent(new[] { "g1", "g2", "both" }, await CompleteBash("arb", "go", ""));
        CollectionAssert.AreEquivalent(new[] { "g1", "g2" }, await CompleteBash("arb", "status", "g"));
        CollectionAssert.AreEquivalent(new[] { "repo-a", "repo-b" }, await CompleteBash("arb", "path", "both", ""));
        CollectionAssert.AreEquivalent(new[] { "repo-b" }, await CompleteBash("arb", "path", "both", "repo-b"));
        CollectionAssert.AreEquivalent(Array.Empty<string>(), await CompleteBash("arb", "path", "nope", ""));
    }

    [TestMethod]
    public async Task ZshCompletesEveryGroveAndRepository()
    {
        await AddTwoRepoGrove();
        // Stand-ins for the completion system, which needs a line editor: they print what _arb offers.
        Task<string[]> CompleteZsh(params string[] args) => Complete("zsh", ["-f", "-c", """
            compdef() { }
            _describe() { print -l -- "${(@P)2}" }
            eval "$(arb init zsh)"
            words=("$@"); CURRENT=$#
            _arb
            """, "zsh", .. args]);

        CollectionAssert.AreEquivalent(new[] { "g1", "g2", "both" }, await CompleteZsh("arb", "go", ""));
        CollectionAssert.AreEquivalent(new[] { "repo-a", "repo-b" }, await CompleteZsh("arb", "path", "both", ""));
    }

    [TestMethod]
    public async Task FishCompletesEveryGroveAndRepository()
    {
        await AddTwoRepoGrove();
        Task<string[]> CompleteFish(string line) => Complete("fish", "--no-config", "-c", $"arb init fish | source; complete -C '{line}'");

        CollectionAssert.IsSubsetOf(new[] { "g1", "g2", "both" }, await CompleteFish("arb go "));
        CollectionAssert.IsSubsetOf(new[] { "repo-a", "repo-b" }, await CompleteFish("arb path both "));
    }

    [TestMethod]
    public async Task CompletionReadsOnlyForestState()
    {
        await AddTwoRepoGrove();
        string log = Path.Combine(Root, "calls.log");
        foreach (string tool in new[] { "git", "gh", "herdr" })
        {
            InstallStub(tool, $"echo {tool} >> '{log}'; exit 1");
        }

        CliResult groves = await RunCli("__complete", "groves");
        CliResult repos = await RunCli("__complete", "repos", "both");

        Assert.AreEqual("g1\ng2\nboth\n", groves.StdOut);
        Assert.AreEqual("repo-a\nrepo-b\n", repos.StdOut);
        Assert.IsFalse(File.Exists(log), "completion ran git, gh, or herdr");
        foreach (string shell in new[] { "bash", "zsh", "fish", "pwsh" })
        {
            string script = (await RunCli("init", shell)).StdOut;
            StringAssert.Contains(script, "__complete groves");
            StringAssert.Contains(script, "__complete repos");
            Assert.IsFalse(script.Contains("status --json", StringComparison.Ordinal), shell);
        }
    }
}
