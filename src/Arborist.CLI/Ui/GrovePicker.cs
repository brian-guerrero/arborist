using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Git;
using Arborist.CLI.State;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace Arborist.CLI.Ui;

/// <summary>One grove row in the picker. Labels re-render per frame, so dirty badges filled
/// in by background git reads appear as they arrive without blocking the first render.</summary>
internal sealed class GrovePickerRow
{
    public required GroveEntry Grove { get; init; }

    /// <summary>Number of trees with uncommitted changes; filled in asynchronously.</summary>
    public int DirtyTrees { get; set; }

    /// <summary>The label, most important parts last to go when the terminal is narrow.</summary>
    public List<Segment> Segments() =>
    [
        new(Grove.Name, Fit.Name),
        new(string.IsNullOrWhiteSpace(Grove.Slug) ? string.Empty : $"  ({Grove.Slug})", Fit.DropSecond),
        new(DirtyTrees > 0 ? $"  ●{DirtyTrees} dirty" : string.Empty, Color: "yellow"),
    ];

    public override string ToString() => Grove.Name;
}

/// <summary>
/// The grove picker (AC-Q8, AC-N2): an incremental filter that matches with arb's own key
/// normalization (AC-N7) plus the slug, a live match count, Enter to open, click to select,
/// double-click to open, and per-grove dirty badges filled in by background git reads so the
/// picker opens instantly. The resolution rules themselves (exact, normalized, prefix, fuzzy)
/// stay in ForestPaths.Resolve; the filter only narrows what the picker shows.
/// </summary>
internal static class GrovePicker
{
    public static GroveEntry? Show(
        ForestDocument document,
        List<GroveEntry> groves,
        string filter,
        CliOptions options,
        ArboristConfig config)
    {
        if (groves.Count == 0
            || (filter.Length > 0 && groves.Count(g => Matches(g, filter)) == 0))
        {
            throw new Errors.ArbException(
                "grove-not-found",
                groves.Count == 0 ? "There are no groves." : $"No groves match '{filter}'.",
                "Run arb status to list groves.",
                7);
        }

        bool mouse = ArbUi.MouseEnabled(options, config);
        string query = filter;
        State<bool> stop = new(false);
        GroveEntry? chosen = null;
        long lastPress = 0;
        int lastX = -1;
        int lastY = -1;

        ViewLayout layout = new(ArbUi.ColorEnabled(options));
        OptionList<GrovePickerRow> list = new()
        {
            ActivateOnClick = false,
            ItemTemplate = layout.RowTemplate<GrovePickerRow>(prefix: 2, r => r.Segments()),
        };
        List<GrovePickerRow> rows = groves.Select(g => new GrovePickerRow { Grove = g }).ToList();
        Refilter(list, rows, query, preferred: null);

        void RefilteredList()
        {
            // Enter picks the highlighted row; with no matches there is nothing to pick.
            if ((uint)list.SelectedIndex < (uint)list.Items.Count)
            {
                chosen = list.Items[list.SelectedIndex].Grove;
                stop.Value = true;
            }
        }

        void RefilterTo(string value, string? preferred)
        {
            query = value;
            Refilter(list, rows, query, preferred);
            layout.Changed();
        }

        ArbUi.ArbInputRoot root = new()
        {
            TakeFocus = true,
            AutoFocus = true,
            KeyHandler = e =>
            {
                if (ArbUi.IsCtrlC(e))
                {
                    stop.Value = true;
                    e.Handled = true;
                    return;
                }

                // Keep the focus on the root so the list never handles keys itself.
                if (e.Key is TerminalKey.Tab)
                {
                    e.Handled = true;
                    return;
                }

                if (e.Modifiers != TerminalModifiers.None)
                {
                    return;
                }

                if (e.Key is TerminalKey.Enter or TerminalKey.Space || e.Char == ' ')
                {
                    RefilteredList();
                    e.Handled = true;
                }
                else if (e.Key is TerminalKey.Backspace)
                {
                    if (query.Length > 0)
                    {
                        string? preferred = list.SelectedIndex < list.Items.Count
                            ? list.Items[list.SelectedIndex].Grove.Name
                            : null;
                        RefilterTo(query[..^1], preferred);
                    }

                    e.Handled = true;
                }
                else if (e.Key is TerminalKey.Up)
                {
                    Move(list, -1);
                    e.Handled = true;
                }
                else if (e.Key is TerminalKey.Down)
                {
                    Move(list, 1);
                    e.Handled = true;
                }
                else if (e.Key is TerminalKey.Home)
                {
                    if (list.Items.Count > 0)
                    {
                        list.SelectedIndex = 0;
                    }

                    e.Handled = true;
                }
                else if (e.Key is TerminalKey.End)
                {
                    if (list.Items.Count > 0)
                    {
                        list.SelectedIndex = list.Items.Count - 1;
                    }

                    e.Handled = true;
                }
                else if (e.Key is TerminalKey.PageUp)
                {
                    Move(list, -Math.Max(1, list.Scroll.ViewportHeight));
                    e.Handled = true;
                }
                else if (e.Key is TerminalKey.PageDown)
                {
                    Move(list, Math.Max(1, list.Scroll.ViewportHeight));
                    e.Handled = true;
                }
                else if (e.Char is char typed && !char.IsControl(typed))
                {
                    string? preferred = list.SelectedIndex >= 0 && list.SelectedIndex < list.Items.Count
                        ? list.Items[list.SelectedIndex].Grove.Name
                        : null;
                    RefilterTo(query + typed, preferred);
                    e.Handled = true;
                }
            },
            PointerPressedHandler = e =>
            {
                if (e.Button != TerminalMouseButton.Left)
                {
                    return;
                }

                // Double-click opens; the first click of the pair only selected the row.
                bool doubleClick = e.ClickCount >= 2
                    || e.RawEvent is TerminalMouseEvent { Kind: TerminalMouseKind.DoubleClick };
                long now = Environment.TickCount64;
                if (!doubleClick)
                {
                    doubleClick = now - lastPress < 500
                        && Math.Abs(e.UiX - lastX) <= 2
                        && Math.Abs(e.UiY - lastY) <= 2;
                }

                lastPress = now;
                lastX = e.UiX;
                lastY = e.UiY;
                if (doubleClick)
                {
                    RefilteredList();
                    e.Handled = true;
                    return;
                }

                int? row = ViewLayout.RowAt(list, list.Scroll, list.Items.Count, e.UiX, e.UiY);
                if (row is int index)
                {
                    list.SelectedIndex = index;
                    e.Handled = true;
                }
            },
        };
        root.Content(layout.Frame(
            "Select a grove",
            () =>
            [
                .. ViewLayout.Wrap($"filter: {query} · {list.Items.Count} match(es)", layout.Width),
                .. list.Items.Count == 0
                    ? ViewLayout.Wrap("No grove matches. Backspace edits the filter.", layout.Width)
                    : [],
            ],
            list,
            list.Scroll,
            () => list.SelectedIndex,
            () => layout.Keys(
                ["type to filter", "Enter opens", "Esc cancels"],
                ["↑/↓ or click selects", "double-click opens", "Backspace edits", "Ctrl+C cancels"],
                canToggle: false)));

        StartBadgeLookups(document, config, list, rows, layout);

        ArbUi.Run(root, layout, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);
        return chosen;
    }

    /// <summary>AC-N7: the filter matches through key normalization, and also the slug.</summary>
    private static bool Matches(GroveEntry grove, string query)
    {
        if (query.Length == 0)
        {
            return true;
        }

        if (ForestPaths.NormalizeKey(grove.Name).Contains(ForestPaths.NormalizeKey(query), StringComparison.Ordinal))
        {
            return true;
        }

        return grove.Slug?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    private static void Refilter(OptionList<GrovePickerRow> list, List<GrovePickerRow> rows, string query, string? preferred)
    {
        string? selected = preferred
            ?? ((uint)list.SelectedIndex < (uint)list.Items.Count
                ? list.Items[list.SelectedIndex].Grove.Name
                : null);

        list.Items.Clear();
        foreach (GrovePickerRow row in rows.Where(r => Matches(r.Grove, query)))
        {
            list.Items.Add(row);
        }

        int index = 0;
        for (int i = 0; i < list.Items.Count; i++)
        {
            if (string.Equals(list.Items[i].Grove.Name, selected, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (list.Items.Count > 0)
        {
            list.SelectedIndex = index;
        }
    }

    /// <summary>
    /// Dirty badges: one local git read per tree, in the background, posted back so the
    /// picker never waits on them (AC-N11 keeps `arb go` fast from any directory).
    /// </summary>
    private static void StartBadgeLookups(
        ForestDocument document,
        ArboristConfig config,
        OptionList<GrovePickerRow> list,
        List<GrovePickerRow> rows,
        ViewLayout layout)
    {
        foreach (GrovePickerRow row in rows)
        {
            GroveEntry grove = row.Grove;
            _ = Task.Run(async () =>
            {
                int dirty = 0;
                foreach (string repoName in grove.Repos)
                {
                    if (GitCli.TreeHasChanges(ForestPaths.TreePath(document, config, grove, repoName)))
                    {
                        dirty++;
                    }
                }

                for (int i = 0; i < 100 && list.App is null; i++)
                {
                    await Task.Delay(50);
                }

                if (list.App is { } app)
                {
                    app.Post(() =>
                    {
                        row.DirtyTrees = dirty;
                        layout.Changed();
                    });
                }
            });
        }
    }

    private static void Move(OptionList<GrovePickerRow> list, int delta)
    {
        int count = list.Items.Count;
        if (count == 0)
        {
            return;
        }

        list.SelectedIndex = Math.Clamp(list.SelectedIndex + delta, 0, count - 1);
    }
}
