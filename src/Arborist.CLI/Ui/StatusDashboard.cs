using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Output;
using Arborist.CLI.State;
using Arborist.CLI.Status;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace Arborist.CLI.Ui;

/// <summary>One row of the dashboard list: a grove header or an indented tree row. Labels are
/// recomputed on each render, so PR state filled in asynchronously appears on the next frame.</summary>
internal sealed class DashboardRow
{
    public required bool IsGrove { get; init; }

    public required string GroveName { get; init; }

    /// <summary>The grove title (grove rows).</summary>
    public string? Slug { get; init; }

    /// <summary>The grove state (grove rows).</summary>
    public string? State { get; init; }

    /// <summary>The grove folder (grove rows).</summary>
    public string? GrovePath { get; init; }

    /// <summary>The tree (tree rows).</summary>
    public TreeStatus? Tree { get; init; }

    public override string ToString()
    {
        if (Tree is { } tree)
        {
            if (tree.State == "missing")
            {
                return $"  {tree.Repo}  missing  {tree.Path}";
            }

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

            string pr = tree.Pr is null ? string.Empty : $"  PR #{tree.Pr.Number} {tree.Pr.State}";
            string prune = tree.PruneCandidate is null
                ? string.Empty
                : $"  [{tree.PruneCandidate.Reason}{(tree.PruneCandidate.Safe ? string.Empty : ", unsafe")}]";
            return $"  {tree.Repo}  {tree.Branch}{badges}{pr}{prune}";
        }

        string slug = string.IsNullOrWhiteSpace(Slug) ? string.Empty : $"  \"{Slug}\"";
        return $"{GroveName}{slug} [{State ?? "active"}]  {GrovePath}";
    }
}

/// <summary>
/// The interactive status view for `arb status` on a TTY and for a bare `arb`: one screen of
/// grove and tree state with keyboard and mouse navigation (AC-Q8), actions (open, sync, the
/// prune review, copy path), refresh, optional watch, and PR state filled in asynchronously so
/// the first render is never blocked by a provider (AC-S3).
/// </summary>
internal static class StatusDashboard
{
    private enum DashboardAction
    {
        Quit,
        Prune,
    }

    public static int Show(CliOptions options, ArboristConfig config)
    {
        while (true)
        {
            if (Run(options, config) == DashboardAction.Quit)
            {
                return 0;
            }

            // 'p': hand the terminal to the prune review (a dry run unless --apply was passed),
            // then come back to a refreshed dashboard.
            Prune.PruneCommands.Prune(options, config);
        }
    }

    private static DashboardAction Run(CliOptions options, ArboristConfig config)
    {
        bool mouse = ArbUi.MouseEnabled(options, config);
        bool offline = options.Has("--offline");
        string? groveInput = options.Positionals.ElementAtOrDefault(1);

        // Resolve the optional grove filter once, with the picker on ambiguity; refreshes
        // re-resolve by exact name.
        string? groveName;
        using (StateStore store = StateStore.OpenReadOnly())
        {
            ForestDocument document = store.Load();
            groveName = groveInput is null
                ? null
                : Navigation.NavigationCommands.ResolveWithPicker(document, config, groveInput, options).Grove.Name;
        }

        State<bool> stop = new(false);
        State<string> statusLine = new(string.Empty);
        DashboardAction action = DashboardAction.Quit;
        bool watching = options.Has("--watch");

        OptionList<DashboardRow> list = new();
        RefreshList(list, config, groveName, offline);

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

                if (e.Char is 'q' or 'Q')
                {
                    stop.Value = true;
                    e.Handled = true;
                }
                else if (e.Char is 'r' or 'R')
                {
                    RefreshList(list, config, groveName, offline);
                    e.Handled = true;
                }
                else if (e.Char is 'w' or 'W')
                {
                    watching = !watching;
                    statusLine.Value = watching ? "watching (refreshes every 2 s; w stops)" : "watch stopped";
                    e.Handled = true;
                }
                else if (e.Char is 'c' or 'C')
                {
                    CopySelection(list, statusLine);
                    e.Handled = true;
                }
                else if (e.Char is 'o' or 'O' || e.Key is TerminalKey.Enter)
                {
                    OpenSelection(list, config, statusLine);
                    e.Handled = true;
                }
                else if (e.Char is 's' or 'S')
                {
                    SyncSelection(list, config, statusLine);
                    RefreshList(list, config, groveName, offline);
                    e.Handled = true;
                }
                else if (e.Char is 'p' or 'P')
                {
                    action = DashboardAction.Prune;
                    stop.Value = true;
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
            },
            PointerPressedHandler = e =>
            {
                if (e.Button != TerminalMouseButton.Left)
                {
                    return;
                }

                // Double-click opens the selected grove's IDE, like Enter and 'o' (AC-Q8).
                bool doubleClick = e.ClickCount >= 2
                    || e.RawEvent is TerminalMouseEvent { Kind: TerminalMouseKind.DoubleClick };
                if (doubleClick)
                {
                    OpenSelection(list, config, statusLine);
                    e.Handled = true;
                    return;
                }

                int? row = RowAt(list, e.UiX, e.UiY);
                if (row is int index)
                {
                    list.SelectedIndex = index;
                    e.Handled = true;
                }
            },
        };

        root.Content(
            new Group("arb status")
                .Padding(1)
                .Content(
                    new VStack(
                        new TextBlock(() => $"forest: {ConfigStore.ForestRoot(config)}{(watching ? "  (watching)" : string.Empty)}"),
                        list,
                        new TextBlock(() => statusLine.Value),
                        new TextBlock("↑/↓ or click selects · r refresh · o or Enter opens · s syncs · p prune · c copies path · w watch · q quits"))
                    .Spacing(1)));

        // AC-S3: provider lookups start after the first local render (RefreshList) and post
        // their results back, so PR state fills in on later frames.
        if (watching)
        {
            StartWatch(root, () => watching && !stop.Value, () => RefreshList(list, config, groveName, offline));
        }

        ArbUi.Run(root, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);
        return action;
    }

    /// <summary>Rebuilds the row list from live git state. Runs on the UI thread (input or Post).</summary>
    private static void RefreshList(OptionList<DashboardRow> list, ArboristConfig config, string? groveName, bool offline)
    {
        ForestDocument document;
        using (StateStore store = StateStore.OpenReadOnly())
        {
            document = store.Load();
        }

        List<GroveEntry> groves = groveName is null
            ? document.Groves
            : [ForestPaths.Resolve(document, config, groveName).Grove];
        StatusResult result = StatusCommands.Build(document, config, groves, offline);
        List<(RepoEntry? Repo, string Branch, TreeStatus Tree)> lookups = ProviderLookups(document, config, groves, result);

        string? selectedKey = SelectedKey(list);
        List<DashboardRow> rows = [];
        foreach (GroveStatus grove in result.Groves)
        {
            rows.Add(new DashboardRow
            {
                IsGrove = true,
                GroveName = grove.Name,
                Slug = grove.Slug,
                State = grove.State,
                GrovePath = grove.Path,
            });
            foreach (TreeStatus tree in grove.Trees)
            {
                rows.Add(new DashboardRow { IsGrove = false, GroveName = grove.Name, Tree = tree });
            }
        }

        list.Items.Clear();
        foreach (DashboardRow row in rows)
        {
            list.Items.Add(row);
        }

        // Keep the selection on the same row when it is still there.
        int index = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (string.Equals(RowKey(rows[i]), selectedKey, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (rows.Count > 0)
        {
            list.SelectedIndex = index;
        }

        StartProviderLookups(list, lookups);
    }

    /// <summary>The (repo, branch, tree) triples a provider can enrich with PR state.</summary>
    private static List<(RepoEntry? Repo, string Branch, TreeStatus Tree)> ProviderLookups(
        ForestDocument document,
        ArboristConfig config,
        List<GroveEntry> groves,
        StatusResult result)
    {
        List<(RepoEntry? Repo, string Branch, TreeStatus Tree)> lookups = [];
        if (!Open.OpenCommands.CommandExists("gh"))
        {
            return lookups;
        }

        foreach (GroveStatus grove in result.Groves)
        {
            GroveEntry? entry = document.Groves.FirstOrDefault(g => string.Equals(g.Name, grove.Name, StringComparison.Ordinal));
            if (entry is null)
            {
                continue;
            }

            string branch = ForestPaths.BranchName(config, entry);
            foreach (TreeStatus tree in grove.Trees.Where(t => t.State != "missing"))
            {
                RepoEntry? repo = document.Repos.FirstOrDefault(r => string.Equals(r.Name, tree.Repo, StringComparison.OrdinalIgnoreCase));
                if (repo?.Provider == "github")
                {
                    lookups.Add((repo, branch, tree));
                }
            }
        }

        return lookups;
    }

    /// <summary>
    /// AC-S3: each provider lookup runs in the background and posts its result back to the
    /// app, so the first render is never blocked and PR state fills in on a later frame.
    /// </summary>
    private static void StartProviderLookups(OptionList<DashboardRow> list, List<(RepoEntry? Repo, string Branch, TreeStatus Tree)> lookups)
    {
        foreach ((RepoEntry? repo, string branch, TreeStatus tree) in lookups)
        {
            _ = Task.Run(async () =>
            {
                TerminalApp? app = await WaitForApp(list);
                if (app is null)
                {
                    return;
                }

                PrInfo? pr = StatusCommands.TryReadPr(repo, branch);
                app.Post(() => tree.Pr = pr);
            });
        }
    }

    private static async Task<TerminalApp?> WaitForApp(OptionList<DashboardRow> list)
    {
        // The visual carries the app once the view is live; the lookups may start a moment
        // before Terminal.Live does, so poll briefly.
        for (int i = 0; i < 100 && list.App is null; i++)
        {
            await Task.Delay(50);
        }

        return list.App;
    }

    /// <summary>Watch mode: refresh the dashboard every couple of seconds until it stops.</summary>
    private static void StartWatch(ArbUi.ArbInputRoot root, Func<bool> running, Action refresh)
    {
        _ = Task.Run(async () =>
        {
            while (running())
            {
                await Task.Delay(2000);
                if (!running())
                {
                    return;
                }

                for (int i = 0; i < 100 && root.App is null; i++)
                {
                    await Task.Delay(50);
                }

                if (root.App is not { } app)
                {
                    return;
                }

                app.Post(refresh);
            }
        });
    }

    private static void Move(OptionList<DashboardRow> list, int delta)
    {
        int count = list.Items.Count;
        if (count == 0)
        {
            return;
        }

        list.SelectedIndex = Math.Clamp(list.SelectedIndex + delta, 0, count - 1);
    }

    private static void OpenSelection(OptionList<DashboardRow> list, ArboristConfig config, State<string> statusLine)
    {
        if (SelectedGrove(list) is not { } grove)
        {
            statusLine.Value = "Nothing selected.";
            return;
        }

        try
        {
            using StateStore store = StateStore.OpenReadOnly();
            ForestDocument document = store.Load();
            Open.OpenResult result = Open.OpenCommands.OpenGrove(document, config, grove, ide: null, herdr: false, dryRun: false);
            statusLine.Value = result.Warnings.Count > 0
                ? $"{result.Message} warning: {result.Warnings[0]}"
                : result.Message;
        }
        catch (ArbException error)
        {
            statusLine.Value = error.Message;
        }
    }

    private static void SyncSelection(OptionList<DashboardRow> list, ArboristConfig config, State<string> statusLine)
    {
        if (SelectedGrove(list) is not { } grove)
        {
            statusLine.Value = "Nothing selected.";
            return;
        }

        try
        {
            using StateStore store = StateStore.OpenReadOnly();
            ForestDocument document = store.Load();
            GroveEntry entry = ForestPaths.Resolve(document, config, grove).Grove;
            Sync.SyncGroveResult result = Sync.SyncCommands.SyncGrove(document, config, entry, merge: false, rebase: false);
            statusLine.Value = result.Warnings.Count > 0
                ? $"synced {result.Updated.Count} tree(s), {result.Diverged.Count} diverged · {result.Warnings[0]}"
                : $"synced {result.Updated.Count} tree(s), {result.Diverged.Count} diverged";
        }
        catch (ArbException error)
        {
            statusLine.Value = error.Message;
        }
    }

    private static void CopySelection(OptionList<DashboardRow> list, State<string> statusLine)
    {
        if ((uint)list.SelectedIndex >= (uint)list.Items.Count)
        {
            statusLine.Value = "Nothing selected.";
            return;
        }

        DashboardRow row = list.Items[list.SelectedIndex];
        string path = row.Tree?.Path ?? row.GrovePath ?? string.Empty;
        if (path.Length == 0)
        {
            statusLine.Value = "Nothing selected.";
            return;
        }

        // AC-Q9's copy-path requirement: mouse reporting blocks normal terminal selection, so
        // every screen offers a copy action. OSC 52 works over ssh and needs no dependency.
        Terminal.Clipboard.TrySetText(path);
        statusLine.Value = Terminal.Clipboard.CanSetText
            ? $"copied: {path}"
            : $"clipboard unavailable; path: {path}";
    }

    private static string? SelectedGrove(OptionList<DashboardRow> list)
        => (uint)list.SelectedIndex < (uint)list.Items.Count
            ? list.Items[list.SelectedIndex].GroveName
            : null;

    private static string? SelectedKey(OptionList<DashboardRow> list)
        => (uint)list.SelectedIndex < (uint)list.Items.Count
            ? RowKey(list.Items[list.SelectedIndex])
            : null;

    private static string RowKey(DashboardRow row)
        => row.IsGrove ? $"g:{row.GroveName}" : $"t:{row.GroveName}/{row.Tree?.Repo}";

    /// <summary>The list row under a screen coordinate, or null when the point is outside it.</summary>
    private static int? RowAt(OptionList<DashboardRow> list, int x, int y)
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
}
