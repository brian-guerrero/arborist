using System.Runtime.InteropServices;

using Arborist.CLI.Cli;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;
using Arborist.CLI.State;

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
    internal sealed class ArbInputRoot : ContentVisual
    {
        public Action<KeyEventArgs>? KeyHandler;
        public Action<PointerEventArgs>? PointerPressedHandler;
        private bool _takeFocus;

        /// <summary>The view's layout, whose popup takes all input while it is open.</summary>
        public ViewLayout? Layout { get; init; }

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
            if (!e.Handled && Layout is { PopupOpen: true } layout && !IsCtrlC(e))
            {
                if (e.Key is TerminalKey.Enter or TerminalKey.Escape or TerminalKey.Space || e.Char == ' ')
                {
                    layout.ClosePopup();
                }

                e.Handled = true;
            }
            else if (!e.Handled)
            {
                KeyHandler?.Invoke(e);
            }

            base.OnKeyDown(e);
        }

        protected override void OnPointerPressed(PointerEventArgs e)
        {
            if (Layout is { PopupOpen: true } layout)
            {
                layout.ClosePopup();
                e.Handled = true;
                return;
            }

            PointerPressedHandler?.Invoke(e);
            base.OnPointerPressed(e);
        }
    }

    public static bool IsInteractive => TestHost is not null || (!Console.IsInputRedirected && !Console.IsOutputRedirected);

    /// <summary>Set by tests to run the views over an in-memory terminal; null in production.</summary>
    internal static Action<Visual, ViewLayout, Func<TerminalLoopResult>, bool>? TestHost { get; set; }

    public static bool MouseEnabled(CliOptions options, ArboristConfig config)
        => IsInteractive && !options.Has("--no-mouse") && config.Ui.Mouse;

    /// <summary>State colors in the views; --no-color and NO_COLOR turn them off.</summary>
    public static bool ColorEnabled(CliOptions options)
        => !options.Has("--no-color") && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    /// <summary>True when an interactive view may replace a missing argument.</summary>
    public static bool CanPrompt(CliOptions options)
        => IsInteractive && !options.Json;

    /// <summary>
    /// While a view owns the terminal, ISIG is off, so keyboard Ctrl+C arrives as a plain
    /// '\x03' key instead of SIGINT (AC-Q8). Every view treats that key as cancel or quit.
    /// </summary>
    internal static bool IsCtrlC(KeyEventArgs e) => e.Char == '\x03';

    /// <summary>
    /// Runs an inline live region. Key-driven exits flow through the update callback, which the
    /// host runs after each input event. Ctrl+C (SIGINT) and SIGTERM stop the app itself so the
    /// host's finally block disposes it, which restores the terminal on exit, error, or Ctrl+C
    /// instead of dying in raw mode.
    /// </summary>
    internal static void Run(Visual root, ViewLayout layout, Func<TerminalLoopResult> update, bool mouse)
    {
        if (TestHost is { } testHost)
        {
            testHost(root, layout, update, mouse);
            return;
        }

        // Background git reads block pool threads while their output is read on others. The
        // pool grows by about one thread at a time, which would stall the first refresh.
        ThreadPool.GetMinThreads(out int workers, out int completion);
        ThreadPool.SetMinThreads(Math.Max(workers, 48), completion);

        // The update callback runs every frame, so a resized terminal is re-laid out right away.
        TerminalLoopResult onUpdate()
        {
            layout.Tick();
            return update();
        }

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

    private const string SpinnerGlyphs = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";
    private const int SpinnerMs = 120;
    private static long s_spinnerStep;

    internal static char SpinnerFrame()
        => SpinnerGlyphs[(int)(Environment.TickCount64 / SpinnerMs % SpinnerGlyphs.Length)];

    /// <summary>Called once per frame while work runs; re-renders only when the glyph moves on.</summary>
    internal static void AnimateSpinner(ViewLayout layout)
    {
        long step = Environment.TickCount64 / SpinnerMs;
        if (step != s_spinnerStep)
        {
            s_spinnerStep = step;
            layout.Changed();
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
    /// The new-grove repo selection: a tick list. Space ticks and moves to the next row, Enter
    /// submits, a click ticks, Ctrl+A checks all, Ctrl+N inverts, Esc cancels. Returns null when
    /// cancelled.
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

        ViewLayout layout = new(ColorEnabled(options));

        void Toggle(int index)
        {
            if ((uint)index < (uint)repos.Count)
            {
                list.Checked[index] = !list.Checked[index];
                layout.Changed();
            }
        }

        ArbInputRoot root = new()
        {
            Layout = layout,
            TakeFocus = true,
            AutoFocus = true,
            KeyHandler = e =>
            {
                e.Handled = true;
                bool ctrl = (e.Modifiers & TerminalModifiers.Ctrl) != 0;
                if (IsCtrlC(e))
                {
                    stop.Value = true;
                }
                else if (ctrl && e.Char is TerminalChar.CtrlA or TerminalChar.CtrlN)
                {
                    for (int i = 0; i < repos.Count; i++)
                    {
                        list.Checked[i] = e.Char is TerminalChar.CtrlA || !list.Checked[i];
                    }

                    layout.Changed();
                }
                else if (e.Char is ' ' || e.Key is TerminalKey.Space)
                {
                    // The VT decoder reports a typed space as plain text, not TerminalKey.Space.
                    Toggle(list.SelectedIndex);
                    list.SelectedIndex = Math.Min(list.SelectedIndex + 1, repos.Count - 1);
                }
                else if (e.Key is TerminalKey.Enter || e.Char is 'a' or 'A')
                {
                    accepted = Ticked() > 0;
                    stop.Value = accepted;
                    if (!accepted)
                    {
                        layout.Warn("No repository is ticked. A grove needs at least one: Space ticks the selected row.");
                    }
                }
                else if (e.Char is '?')
                {
                    layout.ToggleAllKeys();
                }
                else if (ViewLayout.Move(e.Key, list.SelectedIndex, repos.Count, list.Scroll) is int index)
                {
                    list.SelectedIndex = index;
                }
                else
                {
                    // Keep the focus on the root; Esc goes on to close the view.
                    e.Handled = e.Key is TerminalKey.Tab;
                }
            },
            PointerPressedHandler = e =>
            {
                if (e.Button == TerminalMouseButton.Left
                    && ViewLayout.RowAt(list, list.Scroll, repos.Count, e.UiX, e.UiY) is int index)
                {
                    list.SelectedIndex = index;
                    Toggle(index);
                    e.Handled = true;
                }
            },
        };
        root.Content(layout.Frame(
            "Select repositories for the new grove",
            () => ViewLayout.Wrap($"Tick the repositories to include: {Ticked()} of {repos.Count} ticked", layout.Width),
            list,
            list.Scroll,
            () => list.SelectedIndex,
            () => layout.Keys(
                ["Space ticks", "Enter creates", "Esc cancels"],
                ["click also ticks", "Ctrl+A all", "Ctrl+N invert", "Ctrl+C cancels"])));

        Run(root, layout, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);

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

    internal enum ConfirmResult
    {
        Confirmed,
        Back,
        Cancelled,
    }

    /// <summary>
    /// A typed confirmation step: the root owns focus and sees every key, so only a typed 'y'
    /// confirms; any other key goes back and Esc or Ctrl+C cancels (AC-Q8: no removal is ever a
    /// single click or key).
    /// </summary>
    internal static ConfirmResult Confirm(string title, string[] lines, bool mouse)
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

        ViewLayout layout = new();
        root.Content(layout.Message(title, () => lines));

        Run(root, layout, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);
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
    /// Confirms a forced removal: only the typed name followed by Enter goes on (AC-P8). The
    /// lines are shown below the prompt, so a small terminal cuts them off and not the prompt.
    /// </summary>
    internal static ConfirmResult ConfirmName(string title, string name, string[] lines, bool mouse)
    {
        State<bool> stop = new(false);
        State<string> typed = new(string.Empty);
        State<bool> wrong = new(false);
        ConfirmResult result = ConfirmResult.Back;

        ArbInputRoot root = new()
        {
            TakeFocus = true,
            AutoFocus = true,
            KeyHandler = e =>
            {
                e.Handled = true;
                if (IsCtrlC(e))
                {
                    result = ConfirmResult.Cancelled;
                    stop.Value = true;
                }
                else if (e.Key is TerminalKey.Escape)
                {
                    stop.Value = true;
                }
                else if (e.Key is TerminalKey.Enter)
                {
                    wrong.Value = typed.Value != name;
                    if (!wrong.Value)
                    {
                        result = ConfirmResult.Confirmed;
                        stop.Value = true;
                    }
                }
                else if (e.Key is TerminalKey.Backspace)
                {
                    typed.Value = typed.Value.Length > 0 ? typed.Value[..^1] : string.Empty;
                }
                else if (e.Char is { } c && !char.IsControl(c))
                {
                    typed.Value += c;
                }
            },
        };

        ViewLayout layout = new();
        root.Content(layout.Message(title, () =>
        [
            $"Type {name} and press Enter to remove. Esc goes back.",
            $"> {typed.Value}_{(wrong.Value ? $"   (this is not {name})" : string.Empty)}",
            .. lines,
        ]));

        Run(root, layout, () => stop.Value ? TerminalLoopResult.Stop : TerminalLoopResult.Continue, mouse);
        return result;
    }

    private static string RepoLabel(RepoEntry repo)
        => $"{repo.Name}  ({repo.Provider}, {repo.DefaultBranch})";
}
