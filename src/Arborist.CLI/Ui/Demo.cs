using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace Arborist.CLI.Ui;

internal static class Demo
{
    public static void Run()
    {
        var selected = new State<string>("(none)");
        var shouldExit = new State<bool>(false);

        var menu = new OptionList<string>(
            [
                "New project",
                "Open project",
                "Recent files",
                "Settings",
                "Quit",
            ],
            selectedIndex: 0)
            .ActivateOnClick(true);

        // When the user activates an item (Enter / click), record it and exit on Quit.
        menu.ItemActivatedRouted += (_, e) =>
        {
            var value = menu.Items[e.Index];
            selected.Value = value;
            if (string.Equals(value, "Quit", StringComparison.Ordinal))
            {
                shouldExit.Value = true;
            }
        };

        var view = new Group("Arborist")
            .Padding(1)
            .Content(
                new VStack(
                    new TextBlock("Pick an option (↑/↓ to move, Enter to select):"),
                    menu,
                    new TextBlock(() => $"Selected: {selected.Value}"))
                .Spacing(1));

        Terminal.Run(view, onUpdate: () => shouldExit.Value
            ? TerminalLoopResult.StopAndKeepVisual
            : TerminalLoopResult.Continue);
    }
}
