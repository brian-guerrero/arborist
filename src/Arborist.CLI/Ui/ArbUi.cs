using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.Output;
using Arborist.CLI.Prune;
using Arborist.CLI.State;
using Arborist.CLI.Status;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Arborist.CLI.Ui;

/// <summary>
/// The interactive views: the grove picker, the new-grove repo selection, the prune review,
/// and the bare-`arb` status view (AC-Q8). Mouse reporting is on only when stdin and stdout
/// are terminals, turns off with --no-mouse or ui.mouse = false, the keyboard always works,
/// removals need a typed confirmation, and the terminal is restored on exit, error, or Ctrl+C.
/// </summary>
internal static class ArbUi
{
    /// <summary>
    /// A hosting root that observes input. Pointer handlers run in the preview phase, before
    /// the child lists handle the event; key handlers run for keys the focused child left
    /// unhandled. When <see cref="TakeFocus"/> is set, the root itself is focused and sees
    /// every key, which is used for views without focusable children (status, confirm).
    /// </summary>
    private sealed class ArbInputRoot : ContentVisual
    {
        public Action<KeyEventArgs>? KeyHandler;
        public Action<PointerEventArgs>? PointerPressedHandler;
        private bool _takeFocus;

        /// <summary>When true, the root is focusable and receives every key itself.</summary>
        public bool TakeFocus
        {
            get => _takeFocus;
            set
            {
                _takeFocus = value;
                Focusable = value;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (!e.Handled)
            {
                KeyHandler?.Invoke(e);
            }

            base.OnKeyDown(e);
        }

        protected override void OnPointerPressed(PointerEventArgs e)
        {
            PointerPressedHandler?.Invoke(e);
            base.OnPointerPressed(e);
        }
    }

    public static bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    public static bool MouseEnabled(CliOptions options, ArboristConfig config)
        => IsInteractive && !options.Has("--no-mouse") && config.Ui.Mouse;

    /// <summary>True when an interactive view may replace a missing argument.</summary>
    public static bool CanPrompt(CliOptions options)
        => IsInteractive && !options.Json;

    /// <summary>
    /// While a view owns the terminal, ISIG is off, so keyboard Ctrl+C arrives as a plain
    /// '\x03' key instead of SIGINT (AC-Q8). Every view treats that key as cancel or quit.
    /// </summary>
    private static bool IsCtrlC(KeyEventArgs e) => e.Char == '\x03';

    /// <summary>
    /// Runs an inline live region. Key-driven exits flow through the update callback, which the
    /// host runs after each input event. Ctrl+C (SIGINT) and SIGTERM stop the app itself so the
    /// host's finally block disposes it, which restores the terminal on exit, error, or Ctrl+C
    /// instead of dying in raw mode.
    /// </summary>
    private static void Run(Visual root, Func<TerminalLoopResult> onUpdate, bool mouse)
    {
        // AC-Q7: re-apply the pre-view termios settings no matter how the view ends. The views
        // switch the tty to raw mode; a leak in the library's scope cleanup would leave the
        // user's shell unable to echo typed characters, so this net restores it unconditionally.
        byte[]? savedTermios = PosixTermios.Snapshot();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                ConsoleCancelEventHandler handler = (_, e) =>
                {
                    if (root.App is { } app)
                    {
                        e.Cancel = true;
                        app.Stop();
                    }
                };
                Console.CancelKeyPress += handler;
                try
                {
                    Terminal.Live(
                        root,
                        onUpdate,
                        new TerminalLiveOptions { EnableMouse = mouse, MouseMode = TerminalMouseMode.Move });
                }
                finally
                {
                    Console.CancelKeyPress -= handler;
                }

                return;
            }

            void HandleSignal(PosixSignalContext context)
            {
                // Only intercept the signal once the view owns the terminal; before that, the
                // default behavior is correct because no raw mode has been entered.
                if (root.App is { } app)
                {
                    context.Cancel = true;
                    app.Stop();
                }
            }

            List<PosixSignalRegistration> registrations =
            [
                PosixSignalRegistration.Create(PosixSignal.SIGINT, HandleSignal),
                PosixSignalRegistration.Create(PosixSignal.SIGTERM, HandleSignal),
            ];
            try
            {
                Terminal.Live(
                    root,
                    onUpdate,
                    new TerminalLiveOptions { EnableMouse = mouse, MouseMode = TerminalMouseMode.Move });
            }
            finally
            {
                foreach (PosixSignalRegistration registration in registrations)
                {
                    registration.Dispose();
                }
            }
        }
        finally
        {
            // AC-Q7: stop the UI library's input worker before restoring. The worker's stop
            // path re-applies a termios snapshot taken while the view held the terminal; if it
            // ran at process exit instead, it would clobber every earlier restore and leave
            // the user's shell without echo. Stopping it here makes that restore happen first,
            // so the snapshot re-applied below is the final word.
            TryStopInputWorker();
            PosixTermios.Restore(savedTermios);
        }
    }

    private static void TryStopInputWorker()
    {
        try
        {
            TerminalInstance? instance = XenoAtom.Terminal.Terminal.Instance;
            if (instance is { IsInputRunning: true })
            {
                instance.StopInputAsync().GetAwaiter().GetResult();
            }
        }
        catch (Exception)
        {
            // Best-effort: PosixTermios.Restore is the actual safety net.
        }
    }

    /// <summary>
    /// The grove picker: click selects, double-click opens, the wheel moves the selection,
    /// and the keyboard (arrows, type-to-jump, Enter) always works. Returns null when cancelled.
    /// </summary>
    public static GroveEntry? PickGrove(
        List<GroveEntry> groves,
        string filter,
        CliOptions options,
        ArboristConfig config)
    {
        List<GroveEntry> matches = groves
            .Where(g => string.IsNullOrEmpty(filter)
                || g.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (g.Slug?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();
        if (matches.Count == 0)
        {
            throw new ArbException(
                "grove-not-found",
                string.IsNullOrEmpty(filter) ? "There are no groves." : $"No groves match '{filter}'.",
                "Run arb status to list groves.",
                7);
        }

        bool mouse = MouseEnabled(options, config);
        State<bool> stop = new(false);
        int? chosen = null;

        OptionList<string> list = new(matches.Select(GroveLabel).ToList(), 0)
        {
            ActivateOnClick = false,
        };
        list.ItemActivatedRouted += (_, e) =>
        {
            chosen = e.Index;
            stop.Value = true;
        };

        long lastPress = 0;
        int lastX = -1;
        int lastY = -1;
        ArbInputRoot root = new()
        {
            KeyHandler = e =>
            {
                if (IsCtrlC(e))
                {
                    stop.Value = true;
                    e.Handled = true;
                }
            },
            PointerPressedHandler = e =>
            {
                if (e.Button != TerminalMouseButton.Left)
                {
                    return;
                }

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
                    // The first click of the pair has already selected this row.
                    chosen = list.SelectedIndex;
                    stop.Value = true;
                }
            },
        };
        root.Content(
            new Group("Select a grove")
                .Padding(1)
                .Content(
                    new VStack(
                        new TextBlock("↑/↓ or type to jump · Enter opens · click selects · double-click opens · Esc or Ctrl+C cancels"),
                        list)
                    .Spacing(1)));

        Run(root, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);
        return chosen is int index && index >= 0 && index < matches.Count ? matches[index] : null;
    }

    /// <summary>
    /// The new-grove repo selection: a tick list. Click or Space ticks, Ctrl+A checks all,
    /// Ctrl+N inverts, 'a' accepts, Esc cancels. Returns null when cancelled.
    /// </summary>
    public static List<string>? PickRepos(List<RepoEntry> repos, CliOptions options, ArboristConfig config)
    {
        if (repos.Count == 0)
        {
            throw new ArbException(
                "repo-missing",
                "There are no registered repositories.",
                "Run arb forest add <path> first.",
                7);
        }

        bool mouse = MouseEnabled(options, config);
        State<bool> stop = new(false);
        bool accepted = false;

        SelectionList<string> list = new();
        foreach (RepoEntry repo in repos)
        {
            list.AddItem(RepoLabel(repo), isChecked: false);
        }

        int Ticked()
        {
            int ticked = 0;
            for (int i = 0; i < list.Checked.Count; i++)
            {
                if (list.Checked[i])
                {
                    ticked++;
                }
            }

            return ticked;
        }

        ArbInputRoot root = new()
        {
            KeyHandler = e =>
            {
                if (IsCtrlC(e))
                {
                    stop.Value = true;
                    e.Handled = true;
                }
                else if (e.Modifiers == TerminalModifiers.None && e.Char is ' ')
                {
                    // The VT decoder reports a typed space as plain text, not
                    // TerminalKey.Space, so the tick is applied here.
                    int index = list.SelectedIndex;
                    if (index >= 0 && index < list.Checked.Count)
                    {
                        list.Checked[index] = !list.Checked[index];
                        e.Handled = true;
                    }
                }
                else if (e.Char is 'a' or 'A' && Ticked() > 0)
                {
                    accepted = true;
                    stop.Value = true;
                }
            },
        };
        root.Content(
            new Group("Select repositories for the new grove")
                .Padding(1)
                .Content(
                    new VStack(
                        new TextBlock("Tick the repositories to include:"),
                        list,
                        new TextBlock(() => $"{Ticked()} of {repos.Count} ticked · Space/Enter/click ticks · Ctrl+A all · Ctrl+N invert · a accepts · Esc or Ctrl+C cancels"))
                    .Spacing(1)));

        Run(root, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);

        if (!accepted)
        {
            return null;
        }

        List<string> selected = [];
        for (int i = 0; i < repos.Count && i < list.Checked.Count; i++)
        {
            if (list.Checked[i])
            {
                selected.Add(repos[i].Name);
            }
        }

        return selected;
    }

    private enum ConfirmResult
    {
        Confirmed,
        Back,
        Cancelled,
    }

    /// <summary>
    /// The prune review. Clicks and Space only tick trees; 'a' opens a confirm step, and only
    /// a typed 'y' removes anything, so no removal is ever a single click. Returns the approved
    /// candidate paths, or null when cancelled.
    /// </summary>
    public static HashSet<string>? ReviewPrune(
        List<PruneCandidate> candidates,
        CliOptions options,
        ArboristConfig config)
    {
        bool mouse = MouseEnabled(options, config);
        bool[] ticked = candidates.Select(c => c.Safe).ToArray();

        while (true)
        {
            // Review step: the list owns focus; keys it does not handle reach the root.
            State<bool> stop = new(false);
            bool accepted = false;

            SelectionList<string> list = new();
            for (int i = 0; i < candidates.Count; i++)
            {
                PruneCandidate candidate = candidates[i];
                list.AddItem(
                    $"{candidate.Grove}/{candidate.Repo}  {candidate.Reason}{(candidate.Safe ? string.Empty : ", unsafe")}  {candidate.Path}",
                    ticked[i]);
            }

            int Ticked()
            {
                int count = 0;
                for (int i = 0; i < list.Checked.Count; i++)
                {
                    if (list.Checked[i])
                    {
                        count++;
                    }
                }

                return count;
            }

            ArbInputRoot review = new()
            {
                KeyHandler = e =>
                {
                    if (IsCtrlC(e))
                    {
                        stop.Value = true;
                        e.Handled = true;
                    }
                    else if (e.Modifiers == TerminalModifiers.None && e.Char is ' ')
                    {
                        // The VT decoder reports a typed space as plain text, not
                        // TerminalKey.Space, so the tick is applied here.
                        int index = list.SelectedIndex;
                        if (index >= 0 && index < list.Checked.Count)
                        {
                            list.Checked[index] = !list.Checked[index];
                            e.Handled = true;
                        }
                    }
                    else if (e.Char is 'a' or 'A' && Ticked() > 0)
                    {
                        accepted = true;
                        stop.Value = true;
                    }
                },
            };
            review.Content(
                new Group("Prune review (dry run)")
                    .Padding(1)
                    .Content(
                        new VStack(
                            new TextBlock("Tick the trees to remove. A grove is removed only when all its trees are ticked and safe."),
                            list,
                            new TextBlock(() => "Space/Enter/click ticks a tree · Ctrl+A all · Ctrl+N invert · a reviews the removal · Esc or Ctrl+C cancels"))
                        .Spacing(1)));

            Run(review, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);

            if (!accepted)
            {
                return null;
            }

            for (int i = 0; i < ticked.Length && i < list.Checked.Count; i++)
            {
                ticked[i] = list.Checked[i];
            }

            int toRemove = Ticked();

            // Confirm step: the root owns focus and sees every key; only a typed 'y' removes.
            ConfirmResult confirm = RunConfirm(toRemove, mouse);
            if (confirm == ConfirmResult.Cancelled)
            {
                return null;
            }

            if (confirm == ConfirmResult.Confirmed)
            {
                HashSet<string> approved = new(StringComparer.Ordinal);
                for (int i = 0; i < candidates.Count && i < ticked.Length; i++)
                {
                    if (ticked[i])
                    {
                        approved.Add(candidates[i].Path);
                    }
                }

                return approved;
            }
        }
    }

    private static ConfirmResult RunConfirm(int count, bool mouse)
    {
        State<bool> stop = new(false);
        bool confirmed = false;
        bool cancelled = false;
        bool sawKey = false;

        ArbInputRoot root = new()
        {
            TakeFocus = true,
            AutoFocus = true,
            KeyHandler = e =>
            {
                sawKey = true;
                if (e.Char is 'y' or 'Y')
                {
                    confirmed = true;
                }
                else if (IsCtrlC(e))
                {
                    cancelled = true;
                }

                e.Handled = true;
                stop.Value = true;
            },
        };
        root.Content(
            new Group("Confirm removal")
                .Padding(1)
                .Content(
                    new VStack(
                        new TextBlock($"About to remove {count} tree(s) and any grove they empty."),
                        new TextBlock("Type y to remove, or any other key to go back. Esc or Ctrl+C cancels."))
                    .Spacing(1)));

        Run(root, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);
        if (cancelled)
        {
            return ConfirmResult.Cancelled;
        }

        if (confirmed)
        {
            return ConfirmResult.Confirmed;
        }

        return sawKey ? ConfirmResult.Back : ConfirmResult.Cancelled;
    }

    /// <summary>
    /// The interactive status view opened by a bare `arb` on a TTY: one screen of grove and
    /// tree state. 'r' refreshes, 'q' or Esc quits. The root owns focus because text blocks
    /// are not focusable.
    /// </summary>
    public static int StatusView(CliOptions options, ArboristConfig config)
    {
        bool mouse = MouseEnabled(options, config);
        bool offline = options.Has("--offline");

        using StateStore store = StateStore.OpenReadOnly();
        ForestDocument document = store.Load();
        StatusResult result = StatusCommands.Build(document, config, document.Groves, offline);

        List<State<string>> lines = StatusCommands
            .FormatHuman(result)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => new State<string>(line))
            .ToList();

        State<bool> stop = new(false);

        ArbInputRoot root = new()
        {
            TakeFocus = true,
            AutoFocus = true,
            KeyHandler = e =>
            {
                if (e.Char is 'r' or 'R')
                {
                    try
                    {
                        using StateStore freshStore = StateStore.OpenReadOnly();
                        ForestDocument fresh = freshStore.Load();
                        string[] text = StatusCommands
                            .FormatHuman(StatusCommands.Build(fresh, config, fresh.Groves, offline))
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        for (int i = 0; i < lines.Count; i++)
                        {
                            lines[i].Value = i < text.Length ? text[i] : string.Empty;
                        }
                    }
                    catch (ArbException)
                    {
                        // Keep the last rendered state; the next 'r' tries again.
                    }
                }
                else if (e.Char is 'q' or 'Q' || IsCtrlC(e))
                {
                    stop.Value = true;
                }
            },
        };

        List<Visual> content = lines.Select<State<string>, Visual>(line => new TextBlock(() => line.Value)).ToList();
        content.Add(new TextBlock(string.Empty));
        content.Add(new TextBlock("r refresh · q, Esc, or Ctrl+C quits"));
        root.Content(
            new Group("arb status")
                .Padding(1)
                .Content(new VStack([.. content]).Spacing(0)));

        Run(root, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);
        return 0;
    }

    private static string GroveLabel(GroveEntry grove)
        => string.IsNullOrWhiteSpace(grove.Slug)
            ? grove.Name
            : $"{grove.Name}  ({grove.Slug})";

    private static string RepoLabel(RepoEntry repo)
        => $"{repo.Name}  ({repo.Provider}, {repo.DefaultBranch})";
}
