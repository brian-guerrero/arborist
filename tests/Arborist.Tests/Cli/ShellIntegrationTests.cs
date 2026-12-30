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
}
