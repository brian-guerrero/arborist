using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Arborist.Tests.Support;

namespace Arborist.Tests.Views;

/// <summary>What only a real terminal can show (AC-Q7/Q8): arb opens its views on a tty by itself
/// and hands the tty back with its settings as it found them, however the view ends. The views'
/// own behavior is tested in-process in the other classes of this folder.</summary>
[TestClass]
public sealed class TerminalTests : ForestTest
{
    [TestInitialize]
    public async Task Initialize()
    {
        await AddRepos("repo-a");
        await NewGrove("g1");
    }

    /// <summary>Runs a command between two readings of the terminal's settings.</summary>
    private TerminalSession Open(string command)
        => OpenTerminal($"echo TTY:$(tty); echo BEFORE:$(stty -g); {command}; code=$?; echo; echo EXIT:$code; echo AFTER:$(stty -g)");

    private static async Task AssertEndsRestored(TerminalSession terminal)
    {
        string output = await terminal.Finish();
        Assert.AreEqual("0", terminal.Value("EXIT"), output);
        Assert.AreNotEqual(string.Empty, terminal.Value("BEFORE"), output);
        Assert.AreEqual(terminal.Value("BEFORE"), terminal.Value("AFTER"), "the view left the terminal's settings changed");
        Assert.IsFalse(output.Contains("An unexpected error occurred", StringComparison.Ordinal), output);
    }

    [TestMethod]
    [DataRow("q")]
    [DataRow("\x1b", DisplayName = "Esc")]
    [DataRow("\x03", DisplayName = "Ctrl+C")]
    public async Task QuittingTheStatusViewRestoresTheTerminal(string key)
    {
        using TerminalSession terminal = Open("arb");
        await terminal.WaitFor("g1");
        terminal.Type(key);

        await AssertEndsRestored(terminal);
    }

    [TestMethod]
    public async Task SigtermClosesTheStatusViewAndRestoresTheTerminal()
    {
        using TerminalSession terminal = Open("timeout --foreground --preserve-status 4 arb");
        await terminal.WaitFor("g1");

        await AssertEndsRestored(terminal);
    }

    [TestMethod]
    public async Task TheTypedConfirmationPrunesAndRestoresTheTerminal()
    {
        MergeGroveIntoMain("g1", "repo-a");
        using TerminalSession terminal = Open("arb prune --apply");
        await terminal.WaitFor("1 tree(s) ticked");
        terminal.Type("\r");
        await terminal.WaitFor("Type y to");
        Assert.IsTrue(Directory.Exists(GrovePath("g1")), "removed before the y");
        terminal.Type("y");

        await AssertEndsRestored(terminal);
        Assert.IsFalse(Directory.Exists(GrovePath("g1")), terminal.Output);
    }

    [TestMethod]
    public async Task ResizingTheTerminalRedrawsTheView()
    {
        using TerminalSession terminal = Open("arb status --offline");
        await terminal.WaitFor("[active]");
        foreach ((int columns, int rows, int narrowest) in new[] { (50, 14, 40), (120, 40, 110) })
        {
            int before = terminal.Output.Length;
            terminal.Type(string.Empty);
            await Execute(Root, "stty", "-F", terminal.Value("TTY"), "cols", $"{columns}", "rows", $"{rows}");
            await terminal.WaitFor("┘");
            int width = Regex.Match(terminal.Output[before..], "└─+┘").Length;
            Assert.IsTrue(width >= narrowest && width <= columns, $"the border is {width} wide at {columns}x{rows}");
        }

        terminal.Type("q");
        await AssertEndsRestored(terminal);
    }

    [TestMethod]
    public async Task JsonOnATtyPrintsOneDocumentInsteadOfTheDashboard()
    {
        using TerminalSession terminal = OpenTerminal("arb status --json");

        // On a tty the .NET console announces its keypad mode first; the rest is the document.
        string document = Regex.Replace(await terminal.Finish(), @"\x1b(\[\?1[hl]|[=>])", string.Empty);

        Assert.AreEqual("1", JsonNode.Parse(document)!["schemaVersion"]!.ToString());
    }
}
