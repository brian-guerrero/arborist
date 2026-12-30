using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Output;
using Arborist.CLI.State;
using Arborist.CLI.Status;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Arborist.CLI.Ui;

/// <summary>One row of the dashboard list: a grove header or an indented tree row. Labels are
/// recomputed on each render, so git and PR state filled in later appears on the next frame.</summary>
internal sealed class DashboardRow
{
    public required bool IsGrove { get; init; }

    public required string GroveName { get; init; }

    /// <summary>The grove title (grove rows).</summary>
    public string? Slug { get; init; }

    /// <summary>The grove state (grove rows).</summary>
    public string? State { get; set; }

    /// <summary>The grove folder (grove rows).</summary>
    public string? GrovePath { get; init; }

    /// <summary>The repository (tree rows), known from saved state before git is read.</summary>
    public string? Repo { get; init; }

    /// <summary>The tree folder (tree rows), known from saved state.</summary>
    public string? TreePath { get; init; }

    /// <summary>Live git state (tree rows); null until the first read finishes.</summary>
    public TreeStatus? Tree { get; set; }

    /// <summary>Why the last git read failed (tree rows).</summary>
    public string? Error { get; set; }

    /// <summary>PR state (tree rows). Kept across refreshes, which only read local git.</summary>
    public PrInfo? Pr { get; set; }

    public string Key => IsGrove ? $"g:{GroveName}" : $"t:{GroveName}/{Repo}";

    public string Path => (IsGrove ? GrovePath : TreePath) ?? string.Empty;

    /// <summary>The label, by priority: a narrow terminal drops the path, then the slug, then
    /// trims the branch. Counts and state always stay.</summary>
    public List<Segment> Segments()
    {
        if (IsGrove)
        {
            string? color = State switch { "missing" => "red", "partial" => "yellow", _ => null };
            return
            [
                new(GroveName, Fit.Name),
                new(string.IsNullOrWhiteSpace(Slug) ? string.Empty : $"  \"{Slug}\"", Fit.DropSecond),
                new(State is null ? string.Empty : $" [{State}]", Color: color),
                new($"  {GrovePath}", Fit.DropFirst),
            ];
        }

        List<Segment> segments = [new("  "), new(Repo ?? string.Empty, Fit.Name)];
        if (Error is not null)
        {
            segments.Add(new("  unreadable", Color: "red"));
            segments.Add(new($"  {Error}", Fit.DropFirst));
        }
        else if (Tree is not { } tree)
        {
            segments.Add(new("  …"));
        }
        else if (tree.State == "missing")
        {
            segments.Add(new("  missing", Color: "red"));
            segments.Add(new($"  {tree.Path}", Fit.DropFirst));
        }
        else
        {
            segments.Add(new($"  {tree.Branch}", Fit.Trim));
            segments.Add(new(tree.Ahead > 0 ? $" ↑{tree.Ahead}" : string.Empty, Color: "cyan"));
            segments.Add(new(tree.Behind > 0 ? $" ↓{tree.Behind}" : string.Empty, Color: "cyan"));
            segments.Add(new(tree.DirtyFiles > 0 ? $" ●{tree.DirtyFiles}" : string.Empty, Color: "yellow"));
            if (Pr is { } pr)
            {
                segments.Add(new(
                    $"  PR #{pr.Number} {pr.State}",
                    Fit.DropLast,
                    pr.State switch { "open" => "green", "merged" => "magenta", "closed" => "red", _ => null }));
            }

            if (tree.PruneCandidate is { } prune)
            {
                segments.Add(new($"  [{prune.Reason}{(prune.Safe ? string.Empty : ", unsafe")}]", Fit.DropLast));
            }
        }

        return segments;
    }

    public override string ToString() => Repo ?? GroveName;
}

/// <summary>
/// The interactive status view for `arb status` on a TTY and for a bare `arb`: one screen of
/// grove and tree state with keyboard and mouse navigation (AC-Q8, AC-Q9). The first frame comes
/// from saved state alone; git reads, sync, open, and provider lookups (AC-S3) all run in the
/// background and post their results back, so navigation and quit never wait on them. Every
/// field below is only touched on the UI thread.
/// </summary>
internal sealed class StatusDashboard
{
    private const int WatchIntervalMs = 2000;
    private const int PrTimeoutMs = 10000;

    /// <summary>What a background action did. Problems open the warning popup (AC-Q12).</summary>
    private sealed record WorkResult(string Message, IReadOnlyList<string> Problems);

    private enum DashboardAction
    {
        Quit,
        Prune,
    }

    private readonly CliOptions _options;
    private readonly ArboristConfig _config;
    private readonly string? _groveName;
    private readonly string _forestRoot;
    private readonly ViewLayout _layout;
    private readonly OptionList<DashboardRow> _list;
    private readonly ArbUi.ArbInputRoot _root;

    /// <summary>Cancels background reads when the view closes, which also drops late results.</summary>
    private readonly CancellationTokenSource _closed = new();

    private List<DashboardRow> _rows = [];
    private DashboardAction _action = DashboardAction.Quit;
    private bool _stop;
    private bool _started;
    private string _message = string.Empty;

    private bool _refreshing;
    private bool _refreshAgain;
    private bool _refreshAgainWithPrs;
    private int _readTrees;
    private int _totalTrees;
    private long _lastRefresh;
    private bool _watching;
    private bool _readingPrs;

    private string? _busy;
    private Task<WorkResult> _work = Task.FromResult(new WorkResult(string.Empty, []));

    private string _filter = string.Empty;
    private bool _typingFilter;

    public static int Show(CliOptions options, ArboristConfig config)
    {
        while (true)
        {
            if (new StatusDashboard(options, config).Run() == DashboardAction.Quit)
            {
                return 0;
            }

            // 'p': hand the terminal to the prune review (a dry run unless --apply was passed),
            // then come back to a refreshed dashboard.
            Prune.PruneCommands.Prune(options, config);
        }
    }

    private StatusDashboard(CliOptions options, ArboristConfig config)
    {
        _options = options;
        _config = config;
        _watching = options.Has("--watch");
        _layout = new ViewLayout(ArbUi.ColorEnabled(options));
        _list = new OptionList<DashboardRow>
        {
            ItemTemplate = _layout.RowTemplate<DashboardRow>(prefix: 2, r => r.Segments()),
        };

        // Resolve the optional grove filter once, with the picker on ambiguity; refreshes
        // re-resolve by exact name.
        using (StateStore store = StateStore.OpenReadOnly())
        {
            ForestDocument document = store.Load();
            _groveName = options.Positionals.ElementAtOrDefault(1) is string input
                ? Navigation.NavigationCommands.ResolveWithPicker(document, config, input, options).Grove.Name
                : null;
            _forestRoot = ForestPaths.ForestRoot(document, config);
            SetRows(document, Groves(document));
        }

        _root = new ArbUi.ArbInputRoot
        {
            Layout = _layout,
            TakeFocus = true,
            AutoFocus = true,
            KeyHandler = OnKey,
            PointerPressedHandler = OnPointer,
        };
        _root.Content(_layout.Frame("arb status", Header, _list, _list.Scroll, () => _list.SelectedIndex, Footer));
    }

    private DashboardAction Run()
    {
        ArbUi.Run(_root, _layout, Update, ArbUi.MouseEnabled(_options, _config));
        _closed.Cancel();

        // A sync or open that is still running is finished, not cut off halfway. The terminal is
        // already restored here, so Ctrl+C interrupts the wait as usual.
        if (!_work.IsCompleted)
        {
            Console.Error.WriteLine($"Finishing: {_busy} (Ctrl+C stops waiting)");
            WorkResult result = _work.Result;
            Console.Error.WriteLine(string.Join(Environment.NewLine, [result.Message, .. result.Problems.Select(p => $"warning: {p}")]));
        }

        return _action;
    }

    /// <summary>Runs every frame: starts the first refresh, the watch ticks, and the spinner.</summary>
    private TerminalLoopResult Update()
    {
        if (!_started && _root.App is not null)
        {
            _started = true;
            Refresh(withPrs: true);
        }

        if (_watching && _started && !_refreshing && _busy is null
            && Environment.TickCount64 - _lastRefresh >= WatchIntervalMs)
        {
            Refresh(withPrs: false);
        }

        if (_refreshing || _busy is not null)
        {
            ArbUi.AnimateSpinner(_layout);
        }

        return _stop ? TerminalLoopResult.Stop : TerminalLoopResult.Continue;
    }

    private List<string> Header()
    {
        // The refresh state comes first so a long forest path cannot push it off the line.
        string refresh = _refreshing ? $"{ArbUi.SpinnerFrame()} reading {_readTrees}/{_totalTrees} · " : string.Empty;
        string watch = _watching ? "  (watching)" : string.Empty;
        int room = _layout.Width - ViewLayout.CellWidth($"{refresh}forest: {watch}");
        List<string> lines = [$"{refresh}forest: {ViewLayout.TrimStart(_forestRoot, Math.Max(8, room))}{watch}"];

        if (_typingFilter || _filter.Length > 0)
        {
            lines.Add(ViewLayout.TrimEnd(
                $"filter: {_filter}{(_typingFilter ? "▏" : string.Empty)} · {_list.Items.Count(r => r.IsGrove)} grove(s)",
                _layout.Width));
        }

        if (_rows.Count == 0)
        {
            lines.AddRange(ViewLayout.Wrap("No groves yet. Create one with: arb new <key>", _layout.Width));
        }
        else if (_list.Items.Count == 0)
        {
            lines.AddRange(ViewLayout.Wrap("Nothing matches. Esc clears the filter.", _layout.Width));
        }

        return lines;
    }

    private List<string> Footer()
    {
        string message = _busy is null ? _message : $"{ArbUi.SpinnerFrame()} {_busy}";
        List<string> lines = _layout.Detail(
            Selected?.Path ?? string.Empty,
            _rows.Select(r => r.Path),
            keepEnd: true);

        // On a tiny screen a message replaces the path instead of taking another row.
        if (_layout.Compact && message.Length > 0)
        {
            lines.Clear();
        }

        if (_layout.Roomy || message.Length > 0)
        {
            List<string> wrapped = ViewLayout.Wrap(message, _layout.Width);
            int max = _layout.Roomy ? 3 : 1;
            lines.AddRange(wrapped.Count <= max
                ? wrapped
                : [.. wrapped[..(max - 1)], ViewLayout.TrimEnd(string.Join(' ', wrapped[(max - 1)..]), _layout.Width)]);
        }

        lines.AddRange(_typingFilter
            ? _layout.Keys(["type to filter", "Enter keeps it", "Esc clears"], [], canToggle: false)
            : _layout.Keys(
                ["o opens", "s syncs", "r refresh", "q quits"],
                ["↑/↓ or click selects", "Enter or double-click opens", "p prune", "/ filters", "c copies path", "w watch"]));
        return lines;
    }

    private DashboardRow? Selected
        => (uint)_list.SelectedIndex < (uint)_list.Items.Count ? _list.Items[_list.SelectedIndex] : null;

    private void OnKey(KeyEventArgs e)
    {
        if (ArbUi.IsCtrlC(e))
        {
            _stop = true;
            e.Handled = true;
            return;
        }

        // Keep the focus on the root so the list never handles keys itself.
        if (e.Key is TerminalKey.Tab)
        {
            e.Handled = true;
            return;
        }

        if (e.Modifiers != TerminalModifiers.None && !(_typingFilter && e.Modifiers == TerminalModifiers.Shift))
        {
            return;
        }

        if (OnNavigationKey(e.Key) || (_typingFilter ? OnFilterKey(e) : OnActionKey(e)))
        {
            e.Handled = true;
        }
    }

    private bool OnNavigationKey(TerminalKey key)
    {
        int page = Math.Max(1, _list.Scroll.ViewportHeight);
        int? delta = key switch
        {
            TerminalKey.Up => -1,
            TerminalKey.Down => 1,
            TerminalKey.PageUp => -page,
            TerminalKey.PageDown => page,
            TerminalKey.Home => -_list.Items.Count,
            TerminalKey.End => _list.Items.Count,
            _ => null,
        };
        if (delta is not int move)
        {
            return false;
        }

        if (_list.Items.Count > 0)
        {
            _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + move, 0, _list.Items.Count - 1);
        }

        return true;
    }

    private bool OnFilterKey(KeyEventArgs e)
    {
        if (e.Key is TerminalKey.Escape)
        {
            _typingFilter = false;
            SetFilter(string.Empty);
        }
        else if (e.Key is TerminalKey.Enter)
        {
            _typingFilter = false;
            _layout.Changed();
        }
        else if (e.Key is TerminalKey.Backspace)
        {
            SetFilter(_filter.Length > 0 ? _filter[..^1] : _filter);
        }
        else if (e.Char is char typed && !char.IsControl(typed))
        {
            SetFilter(_filter + typed);
        }
        else
        {
            return false;
        }

        return true;
    }

    private bool OnActionKey(KeyEventArgs e)
    {
        if (e.Key is TerminalKey.Escape)
        {
            // Esc backs out of a filter first; without one it quits the view.
            if (_filter.Length > 0)
            {
                SetFilter(string.Empty);
            }
            else
            {
                _stop = true;
            }

            return true;
        }

        if (e.Key is TerminalKey.Enter)
        {
            OpenSelection();
            return true;
        }

        switch (e.Char is char c ? char.ToLowerInvariant(c) : '\0')
        {
            case 'q':
                _stop = true;
                break;
            case 'r':
                Refresh(withPrs: true);
                break;
            case 'w':
                _watching = !_watching;
                Say(_watching ? "watching (refreshes every 2 s; w stops)" : "watch stopped");
                break;
            case 'c':
                CopySelection();
                break;
            case 'o':
                OpenSelection();
                break;
            case 's':
                SyncSelection();
                break;
            case 'p' when _busy is not null:
                Say($"Wait for this to finish first: {_busy}");
                break;
            case 'p':
                _action = DashboardAction.Prune;
                _stop = true;
                break;
            case '/':
                _typingFilter = true;
                _layout.Changed();
                break;
            case '?':
                _layout.ToggleAllKeys();
                break;
            default:
                return false;
        }

        return true;
    }

    private void OnPointer(PointerEventArgs e)
    {
        if (e.Button != TerminalMouseButton.Left)
        {
            return;
        }

        // Double-click opens the selected grove's IDE, like Enter and 'o' (AC-Q8).
        if (e.ClickCount >= 2 || e.RawEvent is TerminalMouseEvent { Kind: TerminalMouseKind.DoubleClick })
        {
            OpenSelection();
            e.Handled = true;
        }
        else if (ViewLayout.RowAt(_list, _list.Scroll, _list.Items.Count, e.UiX, e.UiY) is int index)
        {
            _list.SelectedIndex = index;
            e.Handled = true;
        }
    }

    private void Say(string message)
    {
        _message = message;
        _layout.Changed();
    }

    private void SetFilter(string filter)
    {
        _filter = filter;
        ShowRows();
    }

    private List<GroveEntry> Groves(ForestDocument document)
        => _groveName is null
            ? document.Groves
            : [ForestPaths.Resolve(document, _config, _groveName).Grove];

    /// <summary>Rebuilds the rows from saved state, keeping what is already known about each tree.</summary>
    private void SetRows(ForestDocument document, List<GroveEntry> groves)
    {
        Dictionary<string, DashboardRow> known = _rows.ToDictionary(r => r.Key, StringComparer.Ordinal);
        List<DashboardRow> rows = [];
        foreach (GroveEntry grove in groves)
        {
            string groveKey = $"g:{grove.Name}";
            DashboardRow? old = known.GetValueOrDefault(groveKey);
            rows.Add(old is not null && old.Slug == grove.Slug
                ? old
                : new DashboardRow
                {
                    IsGrove = true,
                    GroveName = grove.Name,
                    Slug = grove.Slug,
                    State = old?.State ?? (grove.Repos.Count == 0 ? StatusCommands.GroveState([]) : null),
                    GrovePath = ForestPaths.GrovePath(document, _config, grove),
                });
            rows.AddRange(grove.Repos.Select(repo => known.GetValueOrDefault($"t:{grove.Name}/{repo}")
                ?? new DashboardRow
                {
                    IsGrove = false,
                    GroveName = grove.Name,
                    Repo = repo,
                    TreePath = ForestPaths.TreePath(document, _config, grove, repo),
                }));
        }

        _rows = rows;
        ShowRows();
    }

    /// <summary>Applies the filter. The list is only touched when its rows really change, so a
    /// refresh does not move the selection or the scroll position.</summary>
    private void ShowRows()
    {
        List<DashboardRow> visible = _rows;
        if (_filter.Length > 0)
        {
            // A grove match shows the whole grove; a tree match shows the tree under its grove.
            string key = ForestPaths.NormalizeKey(_filter);
            HashSet<string> groves = _rows
                .Where(r => r.IsGrove
                    && (ForestPaths.NormalizeKey(r.GroveName).Contains(key, StringComparison.Ordinal)
                        || r.Slug?.Contains(_filter, StringComparison.OrdinalIgnoreCase) == true))
                .Select(r => r.GroveName)
                .ToHashSet(StringComparer.Ordinal);
            HashSet<string> parents = [];
            bool TreeMatches(DashboardRow row) => !row.IsGrove
                && (row.Repo!.Contains(_filter, StringComparison.OrdinalIgnoreCase)
                    || row.Tree?.Branch.Contains(_filter, StringComparison.OrdinalIgnoreCase) == true);
            foreach (DashboardRow row in _rows.Where(TreeMatches))
            {
                parents.Add(row.GroveName);
            }

            visible = _rows
                .Where(r => groves.Contains(r.GroveName) || (r.IsGrove ? parents.Contains(r.GroveName) : TreeMatches(r)))
                .ToList();
        }

        if (!visible.SequenceEqual(_list.Items))
        {
            string? selected = Selected?.Key;
            _list.Items.Clear();
            foreach (DashboardRow row in visible)
            {
                _list.Items.Add(row);
            }

            if (visible.Count > 0)
            {
                _list.SelectedIndex = Math.Max(0, visible.FindIndex(r => r.Key == selected));
            }
        }

        _layout.Changed();
    }

    /// <summary>
    /// Reads every tree in the background, one refresh at a time; asking again while one runs
    /// queues a single follow-up. PR state is only looked up on opening and on 'r': a watch tick
    /// would call the provider every two seconds.
    /// </summary>
    private void Refresh(bool withPrs)
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            _refreshAgainWithPrs |= withPrs;
            return;
        }

        if (_root.App is not { } app)
        {
            return;
        }

        _refreshing = true;
        _readTrees = 0;
        _totalTrees = _rows.Count(r => !r.IsGrove);
        _layout.Changed();
        CancellationToken closed = _closed.Token;

        _ = Task.Run(() =>
        {
            ForestDocument? document = null;
            List<GroveEntry> groves = [];
            string? failure = null;
            try
            {
                using (StateStore store = StateStore.OpenReadOnly())
                {
                    document = store.Load();
                }

                groves = Groves(document);
                List<(GroveEntry Grove, string Repo)> trees = groves
                    .SelectMany(g => g.Repos.Select(r => (g, r)))
                    .ToList();
                app.Post(() =>
                {
                    _totalTrees = trees.Count;
                    SetRows(document, groves);
                });
                Parallel.ForEach(
                    trees,
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = closed },
                    item =>
                    {
                        TreeStatus? tree = null;
                        string? error = null;
                        try
                        {
                            tree = StatusCommands.BuildTree(document, _config, item.Grove, item.Repo, [], _config.Groves.StaleDays);
                        }
                        catch (Exception e)
                        {
                            error = e.Message;
                        }

                        app.Post(() => TreeRead(item.Grove.Name, item.Repo, tree, error));
                    });
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                failure = e.Message;
            }

            app.Post(() => RefreshDone(app, withPrs && failure is null ? document : null, groves, failure));
        });
    }

    private void TreeRead(string grove, string repo, TreeStatus? tree, string? error)
    {
        _readTrees++;
        if (_rows.Find(r => r.Key == $"t:{grove}/{repo}") is { } row)
        {
            row.Tree = tree ?? row.Tree;
            row.Error = error;
            List<DashboardRow> siblings = _rows.Where(r => !r.IsGrove && r.GroveName == grove).ToList();
            if (siblings.All(r => r.Tree is not null) && _rows.Find(r => r.Key == $"g:{grove}") is { } parent)
            {
                parent.State = StatusCommands.GroveState([.. siblings.Select(r => r.Tree!)]);
            }
        }

        _layout.Changed();
    }

    private void RefreshDone(TerminalApp app, ForestDocument? prDocument, List<GroveEntry> groves, string? failure)
    {
        _refreshing = false;
        _lastRefresh = Environment.TickCount64;
        if (failure is not null)
        {
            Say($"refresh failed: {failure}");
        }

        // Branch names are known now, so an active filter may match more trees.
        ShowRows();
        if (prDocument is not null)
        {
            ReadPrs(app, prDocument, groves);
        }

        if (_refreshAgain)
        {
            bool withPrs = _refreshAgainWithPrs;
            _refreshAgain = false;
            _refreshAgainWithPrs = false;
            Refresh(withPrs);
        }
    }

    /// <summary>AC-S3: PR state fills in after the local render; --offline skips it.</summary>
    private void ReadPrs(TerminalApp app, ForestDocument document, List<GroveEntry> groves)
    {
        if (_readingPrs || _options.Has("--offline") || !Open.OpenCommands.CommandExists("gh"))
        {
            return;
        }

        List<(DashboardRow Row, RepoEntry Repo, string Branch)> lookups = [];
        foreach (GroveEntry grove in groves)
        {
            string branch = ForestPaths.BranchName(_config, grove);
            foreach (DashboardRow row in _rows.Where(r => r.GroveName == grove.Name && r.Tree is { State: not "missing" }))
            {
                if (document.Repos.Find(r => string.Equals(r.Name, row.Repo, StringComparison.OrdinalIgnoreCase)) is { Provider: "github" } repo)
                {
                    lookups.Add((row, repo, branch));
                }
            }
        }

        _readingPrs = true;
        CancellationToken closed = _closed.Token;
        _ = Task.Run(() =>
        {
            try
            {
                Parallel.ForEach(
                    lookups,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = closed },
                    lookup =>
                    {
                        PrInfo? pr = StatusCommands.TryReadPr(lookup.Repo, lookup.Branch, PrTimeoutMs);
                        app.Post(() =>
                        {
                            // A failed or empty lookup does not erase a PR that is already shown.
                            lookup.Row.Pr = pr ?? lookup.Row.Pr;
                            _layout.Changed();
                        });
                    });
            }
            catch (OperationCanceledException)
            {
                return;
            }

            app.Post(() => _readingPrs = false);
        });
    }

    /// <summary>Runs one action at a time in the background and reports its result.</summary>
    private void StartWork(string label, Func<WorkResult> work, bool refreshAfter)
    {
        if (_busy is not null || _root.App is not { } app)
        {
            Say($"Wait for this to finish first: {_busy}");
            return;
        }

        _busy = label;
        _layout.Changed();
        _work = Task.Run(() =>
        {
            WorkResult result;
            try
            {
                result = work();
            }
            catch (Exception error)
            {
                result = new WorkResult($"{label} failed", [$"{label} failed: {error.Message}"]);
            }

            if (!_closed.IsCancellationRequested)
            {
                app.Post(() =>
                {
                    _busy = null;
                    Say(result.Message);
                    if (result.Problems.Count > 0)
                    {
                        _layout.Warn(string.Join('\n', result.Problems));
                    }

                    if (refreshAfter)
                    {
                        Refresh(withPrs: false);
                    }
                });
            }

            return result;
        });
    }

    private void OpenSelection()
    {
        if (Selected?.GroveName is not { } grove)
        {
            Say("Nothing selected.");
            return;
        }

        StartWork(
            $"opening {grove}",
            () =>
            {
                using StateStore store = StateStore.OpenReadOnly();
                Open.OpenResult result = Open.OpenCommands.OpenGrove(store.Load(), _config, grove, ide: null, herdr: false, dryRun: false);
                return new WorkResult(result.Message, result.Problems);
            },
            refreshAfter: false);
    }

    private void SyncSelection()
    {
        if (Selected?.GroveName is not { } grove)
        {
            Say("Nothing selected.");
            return;
        }

        StartWork(
            $"syncing {grove}",
            () =>
            {
                using StateStore store = StateStore.OpenReadOnly();
                ForestDocument document = store.Load();
                GroveEntry entry = ForestPaths.Resolve(document, _config, grove).Grove;
                Sync.SyncGroveResult result = Sync.SyncCommands.SyncGrove(document, _config, entry, merge: false, rebase: false);
                string summary = $"synced {result.Updated.Count} tree(s), {result.Diverged.Count} diverged";
                return new WorkResult(summary, result.Warnings);
            },
            refreshAfter: true);
    }

    private void CopySelection()
    {
        if (Selected is not { Path.Length: > 0 } row)
        {
            Say("Nothing selected.");
            return;
        }

        // AC-Q9's copy-path requirement: mouse reporting blocks normal terminal selection, so
        // every screen offers a copy action. OSC 52 works over ssh and needs no dependency.
        Terminal.Clipboard.TrySetText(row.Path);
        Say(Terminal.Clipboard.CanSetText ? $"copied: {row.Path}" : $"clipboard unavailable; path: {row.Path}");
    }
}
