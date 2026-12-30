using System.Runtime.ExceptionServices;

using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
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

    public bool Locked => Tree is { Locked: true, Forced: false };

    /// <summary>The label, by priority: a narrow terminal drops the path, then the slug, then
    /// trims the branch. Counts and LOCKED always stay.</summary>
    public List<Segment> Segments()
    {
        if (Tree is { } tree)
        {
            return
            [
                new("  "),
                new(tree.Repo, Fit.Name),
                new($"  {tree.Branch}", Fit.Trim),
                new(tree.Ahead > 0 ? $" ↑{tree.Ahead}" : string.Empty, Color: "cyan"),
                new(tree.Behind > 0 ? $" ↓{tree.Behind}" : string.Empty, Color: "cyan"),
                new(tree.DirtyFiles > 0 ? $" ●{tree.DirtyFiles}" : string.Empty, Color: "yellow"),
                new(tree.Reason.Length > 0 ? $"  [{tree.Reason}]" : string.Empty, Fit.DropLast),
                new(tree.Unknown ? "  unknown" : string.Empty, Color: "yellow"),
                new(tree.Forced ? "  FORCED" : tree.Locked ? "  LOCKED" : string.Empty, Color: "red"),
                new($"  {tree.Path}", Fit.DropFirst),
            ];
        }

        int tickable = Children.Count(c => !c.Locked);
        int ticked = Children.Count(c => c.Ticked);
        string state = Children.Count == 0
            ? "no trees"
            : tickable == 0
                ? "nothing removable"
                : $"{ticked}/{tickable} ticked";
        return
        [
            new(GroveName, Fit.Name),
            new(string.IsNullOrWhiteSpace(Slug) ? string.Empty : $"  ({Slug})", Fit.DropSecond),
            new($"  [{state}]"),
        ];
    }

    public override string ToString() => Tree?.Repo ?? GroveName;
}

/// <summary>
/// The prune review (AC-Q8): every grove and every tree in the forest, tickable individually or
/// grove by grove. Dirty and unpushed trees are listed but locked until f forces them (AC-P8),
/// with the reason and the unlock hint shown for the selected row. The view opens at once and evaluates the trees in the
/// background; nothing can be ticked or accepted until every check has finished. Removal always needs the typed confirmation; a double-click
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
        Func<Action<int, int>, List<PruneGroveModel>> load,
        bool dryRun,
        bool keepBranch,
        CliOptions options,
        ArboristConfig config)
    {
        bool mouse = ArbUi.MouseEnabled(options, config);
        ViewLayout layout = new(ArbUi.ColorEnabled(options));
        List<PruneRow> rows = [];
        bool loading = true;
        bool started = false;
        int checkedTrees = 0;
        int totalTrees = 0;
        ExceptionDispatchInfo? loadError = null;

        while (true)
        {
            // Review step: the root owns focus and sees every key; the list only renders.
            State<bool> stop = new(false);
            bool accepted = false;

            SelectionList<PruneRow> list = new()
            {
                ItemTemplate = layout.RowTemplate<PruneRow>(prefix: 4, r => r.Segments()),
            };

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

            void FillList()
            {
                foreach (PruneRow row in rows)
                {
                    list.AddItem(row, isChecked: IsTicked(row));
                }

                if (rows.Count > 0)
                {
                    list.SelectedIndex = FirstTreeRow();
                }
            }

            FillList();

            void Sync(PruneRow row)
            {
                list.Checked[row.FlatIndex] = IsTicked(row);
                layout.Changed();
            }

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

            // Space ticks and goes on to the next choice: past a grove row that is the next grove,
            // because the row already ticked its trees.
            void TickAndMoveOn(int index)
            {
                if ((uint)index >= (uint)rows.Count)
                {
                    return;
                }

                PruneRow row = rows[index];
                if (row is { Locked: true, Tree: { } tree })
                {
                    layout.Warn($"{tree.Grove}/{tree.Repo} is locked: {tree.LockWhy}\n{tree.UnlockHint}");
                    return;
                }

                if (row.IsGrove && row.Children.All(c => c.Locked))
                {
                    layout.Warn($"Nothing in {row.GroveName} can be removed. Select one of its trees to see why.");
                    return;
                }

                ToggleAt(index);
                int next = row.IsGrove ? rows.FindIndex(index + 1, r => r.IsGrove) : index + 1;
                if (next > 0 && next < rows.Count)
                {
                    list.SelectedIndex = next;
                }
            }

            // f forces the one selected tree; f again takes that back.
            void ForceAt(int index)
            {
                if ((uint)index >= (uint)rows.Count)
                {
                    return;
                }

                PruneRow row = rows[index];
                if (row.Tree is not { } tree)
                {
                    layout.Warn("f forces one tree at a time. Select a locked tree first.");
                }
                else if (tree.Unknown)
                {
                    layout.Warn($"{tree.Grove}/{tree.Repo} cannot be forced: it {tree.LockWhy}\n{tree.UnlockHint}");
                }
                else if (!tree.Locked)
                {
                    layout.Warn($"{tree.Grove}/{tree.Repo} is not locked. Space ticks it.");
                }
                else
                {
                    tree.Forced = !tree.Forced;
                    row.Ticked = tree.Forced;
                    Sync(row);
                    Sync(row.GroveRow!);
                }
            }

            void Submit()
            {
                if (loading)
                {
                    return;
                }

                accepted = TickedCount() > 0;
                stop.Value = accepted;
                if (!accepted)
                {
                    layout.Warn("Nothing is ticked, so there is nothing to remove. Space ticks the selected row.");
                }
            }

            ArbUi.ArbInputRoot root = new()
            {
                Layout = layout,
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

                    if (e.Char is '?')
                    {
                        layout.ToggleAllKeys();
                        e.Handled = true;
                        return;
                    }

                    // The VT decoder reports a typed space as plain text, not TerminalKey.Space.
                    if (e.Char == ' ' || e.Key is TerminalKey.Space)
                    {
                        TickAndMoveOn(list.SelectedIndex);
                        e.Handled = true;
                    }
                    else if (e.Char is 'g' or 'G')
                    {
                        ToggleGroveAt(list.SelectedIndex);
                        e.Handled = true;
                    }
                    else if (e.Char is 'f' or 'F')
                    {
                        ForceAt(list.SelectedIndex);
                        e.Handled = true;
                    }
                    else if (e.Key is TerminalKey.Enter || e.Char is 'a' or 'A')
                    {
                        Submit();
                        e.Handled = true;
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
                    int? row = ViewLayout.RowAt(list, list.Scroll, list.Items.Count, e.UiX, e.UiY);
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
            root.Content(layout.Frame(
                dryRun ? "Prune review (dry run)" : "Prune review",
                () => loading
                    ? ViewLayout.Wrap($"{ArbUi.SpinnerFrame()} Checking trees for work that is not merged or pushed: {checkedTrees}/{totalTrees}", layout.Width)
                    : layout.Roomy
                        ? ViewLayout.Wrap("Tick the trees to remove. Ticking a grove ticks all its removable trees; a grove folder is deleted when its last tree goes.", layout.Width)
                        : ViewLayout.Wrap(SummaryLine(rows), layout.Width),
                list,
                list.Scroll,
                () => list.SelectedIndex,
                () => loading
                    ? ["Esc cancels"]
                    :
                    [
                        .. layout.Detail(
                            DetailLine(rows, list.SelectedIndex),
                            rows.Select((_, i) => DetailLine(rows, i)),
                            keepEnd: (uint)list.SelectedIndex < (uint)rows.Count && rows[list.SelectedIndex].Tree is not { Locked: true }),
                        .. layout.Roomy ? ViewLayout.Wrap(SummaryLine(rows), layout.Width) : [],
                        .. layout.Keys(
                            ["Space ticks", "Enter continues", "Esc cancels"],
                            ["f forces a locked tree", "clicking the box also ticks", "g ticks a grove", "Ctrl+A all", "Ctrl+N invert", "Ctrl+C cancels"]),
                    ]));

            TerminalLoopResult Update()
            {
                if (!started && root.App is { } app)
                {
                    started = true;
                    StartLoad(app);
                }

                if (loading)
                {
                    ArbUi.AnimateSpinner(layout);
                }

                return stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue;
            }

            void StartLoad(TerminalApp app)
            {
                _ = Task.Run(() =>
                {
                    List<PruneGroveModel> loaded = [];
                    try
                    {
                        loaded = load((done, total) => app.Post(() =>
                        {
                            checkedTrees = Math.Max(checkedTrees, done);
                            totalTrees = total;
                            layout.Changed();
                        }));
                    }
                    catch (Exception error)
                    {
                        loadError = ExceptionDispatchInfo.Capture(error);
                    }

                    app.Post(() =>
                    {
                        if (loadError is not null)
                        {
                            stop.Value = true;
                            return;
                        }

                        rows = BuildRows(loaded);
                        PreTickSafeCandidates(rows);
                        FillList();
                        loading = false;
                        layout.Changed();
                    });
                });
            }

            ArbUi.Run(root, layout, Update, mouse);
            loadError?.Throw();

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

            // AC-P8: forced trees are confirmed grove by grove, by typing the grove's name.
            List<PruneTreeModel> forced = [.. tickedRows.Select(r => r.Tree!).Where(t => t.Forced)];
            if (!dryRun && forced.Count > 0)
            {
                ArbUi.ConfirmResult named = ConfirmForced(forced, ticked, keepBranch, mouse, layout);
                if (named == ArbUi.ConfirmResult.Cancelled)
                {
                    return null;
                }

                if (named == ArbUi.ConfirmResult.Confirmed)
                {
                    return [.. tickedRows.Select(r => r.Tree!.Path)];
                }

                continue;
            }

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

    /// <summary>Shows what each forced grove would lose and asks for its name. All of them must
    /// be confirmed before anything is removed.</summary>
    private static ArbUi.ConfirmResult ConfirmForced(List<PruneTreeModel> forced, int ticked, bool keepBranch, bool mouse, ViewLayout layout)
    {
        foreach (PruneTreeModel tree in forced)
        {
            try
            {
                tree.AtRisk = ForcedRemoval.Read(tree.Path, keepBranch);
            }
            catch (Exception error) when (error is ArbException or System.ComponentModel.Win32Exception or DirectoryNotFoundException)
            {
                layout.Warn($"{tree.Grove}/{tree.Repo} cannot be forced now, because arb could not read what would be lost: {error.Message}");
                return ArbUi.ConfirmResult.Back;
            }
        }

        List<IGrouping<string, PruneTreeModel>> groves = [.. forced.GroupBy(t => t.Grove)];
        for (int i = 0; i < groves.Count; i++)
        {
            string step = groves.Count > 1 ? $" ({i + 1} of {groves.Count})" : string.Empty;
            string[] lines =
            [
                .. groves[i].SelectMany(Losses),
                $"In all, {ticked} ticked tree(s) go. arb undo brings these files and commits back until the next prune. Files that git ignores cannot be restored.",
            ];
            ArbUi.ConfirmResult result = ArbUi.ConfirmName($"Force removal{step}", groves[i].Key, lines, mouse);
            if (result != ArbUi.ConfirmResult.Confirmed)
            {
                return result;
            }
        }

        return ArbUi.ConfirmResult.Confirmed;
    }

    private static IEnumerable<string> Losses(PruneTreeModel tree)
    {
        WorkAtRisk risk = tree.AtRisk!;
        if (risk.Files.Length > 0)
        {
            yield return $"{tree.Repo} loses {risk.Files.Length} uncommitted file(s): {Some(risk.Files.Select(FileLabel))}";
        }

        if (risk.Commits.Length > 0)
        {
            yield return $"{tree.Repo} loses {risk.Commits.Length} commit(s): {Some(risk.Commits)}";
        }

        if (risk.Files.Length == 0 && risk.Commits.Length == 0)
        {
            yield return $"{tree.Repo}: its commits are also on another branch, so none are lost.";
        }
    }

    private static string Some(IEnumerable<string> items)
    {
        const int Shown = 5;
        List<string> all = [.. items];
        return string.Join(", ", all.Take(Shown)) + (all.Count > Shown ? $", and {all.Count - Shown} more" : string.Empty);
    }

    private static string FileLabel(string statusLine)
    {
        string code = statusLine[..2];
        string what = code == "??" ? "new" : code.Contains('D') ? "deleted" : "changed";
        return $"{statusLine[3..]} ({what})";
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
        return $"{ticked} tree(s) ticked · {locked} locked";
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
            return tree.Forced
                ? $"{tree.Grove}/{tree.Repo}: forced, {tree.LockWhy} — f locks it again"
                : tree.Locked
                ? $"{tree.Grove}/{tree.Repo}: {tree.LockWhy} — {tree.UnlockHint}"
                : $"{tree.Grove}/{tree.Repo}: {tree.Path}";
        }

        return row.GrovePath ?? string.Empty;
    }
}
