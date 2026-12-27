using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Prune;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Styling;

namespace Arborist.CLI.Ui;

/// <summary>
/// One row of the flat review list. Grove rows tick or untick every tickable tree they hold;
/// tree rows tick a single tree. Labels are recomputed on each render so tick counts stay live.
/// </summary>
internal sealed class PruneRow
{
    public required bool IsGrove { get; init; }

    /// <summary>The grove key (both row kinds).</summary>
    public required string GroveName { get; init; }

    public string? Slug { get; init; }

    /// <summary>The grove folder (grove rows).</summary>
    public string? GrovePath { get; init; }

    /// <summary>The tree (tree rows).</summary>
    public PruneTreeModel? Tree { get; init; }

    /// <summary>The grove row this tree row hangs under.</summary>
    public PruneRow? GroveRow { get; init; }

    /// <summary>Grove rows: the tree rows below, in flat order.</summary>
    public List<PruneRow> Children { get; } = [];

    /// <summary>This row's index in the flat list.</summary>
    public int FlatIndex { get; init; }

    /// <summary>Tree rows: the tick state. Grove rows derive theirs from their children.</summary>
    public bool Ticked { get; set; }

    public bool Locked => Tree?.Locked ?? false;

    public override string ToString()
    {
        if (Tree is { } tree)
        {
            string badges = string.Empty;
            if (tree.Ahead > 0)
            {
                badges += $" ↑{tree.Ahead}";
            }

            if (tree.Behind > 0)
            {
                badges += $" ↓{tree.Behind}";
            }

            if (tree.DirtyFiles > 0)
            {
                badges += $" ●{tree.DirtyFiles}";
            }

            string reason = tree.Reason.Length > 0 ? $"  [{tree.Reason}]" : string.Empty;
            string locked = tree.Locked ? "  LOCKED" : string.Empty;
            return $"  {tree.Repo}  {tree.Branch}{badges}{reason}{locked}  {tree.Path}";
        }

        string slug = string.IsNullOrWhiteSpace(Slug) ? string.Empty : $"  ({Slug})";
        int tickable = Children.Count(c => !c.Locked);
        int ticked = Children.Count(c => c.Ticked);
        string state = Children.Count == 0
            ? "no trees"
            : tickable == 0
                ? "nothing removable"
                : $"{ticked}/{tickable} ticked";
        return $"{GroveName}{slug}  [{state}]";
    }
}

/// <summary>
/// The prune review (AC-Q8): every grove and every tree in the forest, tickable individually or
/// grove by grove. Dirty and unpushed trees are listed but locked, with the reason and the unlock
/// hint shown for the selected row. Removal always needs the typed confirmation; a double-click
/// only reaches the confirm step. Returns the approved tree paths, or null when cancelled.
///
/// The list itself never takes focus: the hosting root owns every key, and pointer presses run
/// in the preview phase before the list could toggle anything, so grove rows tick all their
/// tickable trees, locked rows never tick, and Ctrl+A/Ctrl+N operate on tickable trees only.
/// </summary>
internal static class PruneReview
{
    private const int DoubleClickMs = 500;

    public static HashSet<string>? Show(
        List<PruneGroveModel> groves,
        bool dryRun,
        CliOptions options,
        ArboristConfig config)
    {
        bool mouse = ArbUi.MouseEnabled(options, config);
        List<PruneRow> rows = BuildRows(groves);
        PreTickSafeCandidates(rows);

        while (true)
        {
            // Review step: the root owns focus and sees every key; the list only renders.
            State<bool> stop = new(false);
            bool accepted = false;

            SelectionList<PruneRow> list = new();
            foreach (PruneRow row in rows)
            {
                list.AddItem(row, isChecked: IsTicked(row));
            }

            int FirstTreeRow()
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (!rows[i].IsGrove)
                    {
                        return i;
                    }
                }

                return 0;
            }

            list.SelectedIndex = FirstTreeRow();

            void Sync(PruneRow row)
                => list.Checked[row.FlatIndex] = IsTicked(row);

            void ToggleAt(int index)
            {
                if ((uint)index >= (uint)rows.Count)
                {
                    return;
                }

                PruneRow row = rows[index];
                if (row.IsGrove)
                {
                    bool target = !IsTicked(row);
                    foreach (PruneRow child in row.Children.Where(c => !c.Locked))
                    {
                        child.Ticked = target;
                        Sync(child);
                    }
                }
                else if (!row.Locked)
                {
                    row.Ticked = !row.Ticked;
                }

                Sync(row);
            }

            void ToggleGroveAt(int index)
            {
                if ((uint)index >= (uint)rows.Count)
                {
                    return;
                }

                PruneRow row = rows[index];
                PruneRow? groveRow = row.IsGrove ? row : row.GroveRow;
                if (groveRow is not null)
                {
                    ToggleAt(groveRow.FlatIndex);
                }
            }

            void SetTickable(bool value, bool invert)
            {
                foreach (PruneRow row in rows.Where(r => !r.IsGrove && !r.Locked))
                {
                    row.Ticked = invert ? !row.Ticked : value;
                    Sync(row);
                }

                foreach (PruneRow groveRow in rows.Where(r => r.IsGrove))
                {
                    Sync(groveRow);
                }
            }

            int TickedCount() => rows.Count(r => !r.IsGrove && r.Ticked);

            void Move(int delta)
            {
                int count = rows.Count;
                if (count == 0)
                {
                    return;
                }

                list.SelectedIndex = Math.Clamp(list.SelectedIndex + delta, 0, count - 1);
            }

            void Page(int delta)
            {
                int page = Math.Max(1, list.Scroll.ViewportHeight);
                Move(delta * page);
            }

            long lastPress = 0;
            int lastX = -1;
            int lastY = -1;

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

                    // Keep the focus on the root: the list would otherwise start handling keys
                    // itself (Enter, Ctrl+A), which would bypass grove rows and locks.
                    if (e.Key is TerminalKey.Tab)
                    {
                        e.Handled = true;
                        return;
                    }

                    bool ctrl = (e.Modifiers & TerminalModifiers.Ctrl) != 0;
                    if (ctrl && e.Char is TerminalChar.CtrlA)
                    {
                        SetTickable(value: true, invert: false);
                        e.Handled = true;
                        return;
                    }

                    if (ctrl && e.Char is TerminalChar.CtrlN)
                    {
                        SetTickable(value: false, invert: true);
                        e.Handled = true;
                        return;
                    }

                    if (e.Modifiers != TerminalModifiers.None)
                    {
                        return;
                    }

                    // The VT decoder reports a typed space as plain text, not TerminalKey.Space.
                    if (e.Char == ' ' || e.Key is TerminalKey.Space or TerminalKey.Enter)
                    {
                        ToggleAt(list.SelectedIndex);
                        e.Handled = true;
                    }
                    else if (e.Char is 'g' or 'G')
                    {
                        ToggleGroveAt(list.SelectedIndex);
                        e.Handled = true;
                    }
                    else if (e.Char is 'a' or 'A' && TickedCount() > 0)
                    {
                        accepted = true;
                        stop.Value = true;
                    }
                    else if (e.Key is TerminalKey.Up)
                    {
                        Move(-1);
                        e.Handled = true;
                    }
                    else if (e.Key is TerminalKey.Down)
                    {
                        Move(1);
                        e.Handled = true;
                    }
                    else if (e.Key is TerminalKey.Home)
                    {
                        if (rows.Count > 0)
                        {
                            list.SelectedIndex = 0;
                        }

                        e.Handled = true;
                    }
                    else if (e.Key is TerminalKey.End)
                    {
                        if (rows.Count > 0)
                        {
                            list.SelectedIndex = rows.Count - 1;
                        }

                        e.Handled = true;
                    }
                    else if (e.Key is TerminalKey.PageUp)
                    {
                        Page(-1);
                        e.Handled = true;
                    }
                    else if (e.Key is TerminalKey.PageDown)
                    {
                        Page(1);
                        e.Handled = true;
                    }
                },
                PointerPressedHandler = e =>
                {
                    if (e.Button != TerminalMouseButton.Left)
                    {
                        return;
                    }

                    // Double-click accepts: the first click of the pair already ticked the row,
                    // so the second is swallowed to keep that tick. The removal itself still
                    // needs the typed confirmation (AC-Q8).
                    bool doubleClick = e.ClickCount >= 2
                        || e.RawEvent is TerminalMouseEvent { Kind: TerminalMouseKind.DoubleClick };
                    long now = Environment.TickCount64;
                    if (!doubleClick)
                    {
                        doubleClick = now - lastPress < DoubleClickMs
                            && Math.Abs(e.UiX - lastX) <= 2
                            && Math.Abs(e.UiY - lastY) <= 2;
                    }

                    lastPress = now;
                    lastX = e.UiX;
                    lastY = e.UiY;
                    if (doubleClick && TickedCount() > 0)
                    {
                        accepted = true;
                        stop.Value = true;
                        e.Handled = true;
                        return;
                    }

                    // Map the click to a list row. Pointer presses run here in the preview
                    // phase, before the list could toggle a row itself; the click is always
                    // swallowed and applied through ToggleAt so grove rows and locks behave.
                    int? row = RowAt(list, e.UiX, e.UiY);
                    if (row is int index)
                    {
                        list.SelectedIndex = index;
                        if (IsCheckboxHit(list, e.UiX))
                        {
                            ToggleAt(index);
                        }

                        e.Handled = true;
                    }
                },
            };
            root.Content(
                new Group(dryRun ? "Prune review (dry run)" : "Prune review")
                    .Padding(1)
                    .Content(
                        new VStack(
                            new TextBlock(
                                "Tick the trees to remove. Ticking a grove ticks all its removable trees; a grove folder is deleted when its last tree goes."),
                            list,
                            new TextBlock(() => SummaryLine(rows)),
                            new TextBlock(() => DetailLine(rows, list.SelectedIndex)))
                        .Spacing(1)));

            ArbUi.Run(root, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);

            if (!accepted)
            {
                return null;
            }

            int ticked = TickedCount();
            List<PruneRow> tickedRows = rows.Where(r => !r.IsGrove && r.Ticked).ToList();
            var byGrove = tickedRows
                .GroupBy(r => r.GroveName)
                .Select(g => (Name: g.Key, Ticked: g.Count(), Total: rows.First(row => row.IsGrove && row.GroveName == g.Key).Children.Count))
                .ToList();
            int fully = byGrove.Count(g => g.Ticked == g.Total);
            int partially = byGrove.Count - fully;

            // Confirm step: only a typed 'y' proceeds; any other key goes back to the review.
            string title = dryRun ? "Show removal plan" : "Confirm removal";
            string[] lines =
            [
                dryRun
                    ? $"Dry run: {ticked} tree(s) ticked across {byGrove.Count} grove(s)."
                    : $"About to remove {ticked} tree(s): {fully} grove(s) fully, {partially} partially.",
                dryRun
                    ? "Type y to see the exact removal plan, or any other key to go back. Esc or Ctrl+C cancels."
                    : "Type y to remove, or any other key to go back. Esc or Ctrl+C cancels.",
            ];

            ArbUi.ConfirmResult confirm = ArbUi.Confirm(title, lines, mouse);
            if (confirm == ArbUi.ConfirmResult.Cancelled)
            {
                return null;
            }

            if (confirm == ArbUi.ConfirmResult.Confirmed)
            {
                return [.. tickedRows.Select(r => r.Tree!.Path)];
            }

            // Back: return to the review with the ticks kept.
        }
    }

    /// <summary>The list row under a screen coordinate, or null when the point is outside it.</summary>
    private static int? RowAt(SelectionList<PruneRow> list, int x, int y)
    {
        if (list.Bounds.Width <= 0 || list.Bounds.Height <= 0)
        {
            return null;
        }

        if (x < list.Bounds.X || x >= list.Bounds.X + list.Bounds.Width
            || y < list.Bounds.Y || y >= list.Bounds.Y + list.Bounds.Height)
        {
            return null;
        }

        int index = list.Scroll.OffsetY + (y - list.Bounds.Y);
        return (uint)index < (uint)list.Items.Count ? index : null;
    }

    /// <summary>True when the click landed on the row's checkbox glyph (the marker and check
    /// glyphs the list draws before the label), rather than the label itself.</summary>
    private static bool IsCheckboxHit(SelectionList<PruneRow> list, int x)
    {
        SelectionListStyle style = list.GetStyle<SelectionListStyle>();
        int markerWidth = Math.Max(1, TerminalTextUtility.GetRuneWidth(style.FocusMarkerGlyph));
        int checkWidth = Math.Max(
            1,
            Math.Max(
                TerminalTextUtility.GetRuneWidth(style.CheckedGlyph),
                TerminalTextUtility.GetRuneWidth(style.UncheckedGlyph)));
        int relative = x - list.Bounds.X;
        return relative >= markerWidth && relative < markerWidth + checkWidth + Math.Max(0, style.SpaceBetweenGlyphAndText);
    }

    private static List<PruneRow> BuildRows(List<PruneGroveModel> groves)
    {
        List<PruneRow> rows = [];
        foreach (PruneGroveModel grove in groves)
        {
            PruneRow groveRow = new()
            {
                IsGrove = true,
                GroveName = grove.Name,
                Slug = grove.Slug,
                GrovePath = grove.Path,
                FlatIndex = rows.Count,
            };
            rows.Add(groveRow);
            foreach (PruneTreeModel tree in grove.Trees)
            {
                PruneRow treeRow = new()
                {
                    IsGrove = false,
                    GroveName = grove.Name,
                    Tree = tree,
                    GroveRow = groveRow,
                    FlatIndex = rows.Count,
                };
                groveRow.Children.Add(treeRow);
                rows.Add(treeRow);
            }
        }

        return rows;
    }

    /// <summary>Pre-tick the trees arb would prune on its own: safe candidates.</summary>
    private static void PreTickSafeCandidates(List<PruneRow> rows)
    {
        foreach (PruneRow row in rows.Where(r => !r.IsGrove))
        {
            row.Ticked = row.Tree is { Candidate: true, Locked: false, Safe: true };
        }
    }

    private static bool IsTicked(PruneRow row)
    {
        if (row.IsGrove)
        {
            return row.Children.Count > 0
                && row.Children.Where(c => !c.Locked).All(c => c.Ticked);
        }

        return row.Ticked;
    }

    private static string SummaryLine(List<PruneRow> rows)
    {
        int ticked = rows.Count(r => !r.IsGrove && r.Ticked);
        int locked = rows.Count(r => !r.IsGrove && r.Locked);
        return $"{ticked} tree(s) ticked · {locked} locked · Space/Enter or the box ticks · g ticks a grove · Ctrl+A all · Ctrl+N invert · a review · Esc or Ctrl+C cancels";
    }

    private static string DetailLine(List<PruneRow> rows, int selectedIndex)
    {
        if ((uint)selectedIndex >= (uint)rows.Count)
        {
            return string.Empty;
        }

        PruneRow row = rows[selectedIndex];
        if (row.Tree is { } tree)
        {
            return tree.Locked
                ? $"{tree.Grove}/{tree.Repo}: {tree.LockWhy} — {tree.UnlockHint}"
                : $"{tree.Grove}/{tree.Repo}: {tree.Path}";
        }

        return row.GrovePath ?? string.Empty;
    }
}
