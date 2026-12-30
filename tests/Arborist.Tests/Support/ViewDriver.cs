using System.Runtime.ExceptionServices;

using Arborist.CLI.Ui;

using XenoAtom.Terminal;
using XenoAtom.Terminal.Backends;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Hosting;
using XenoAtom.Terminal.UI.Testing;

namespace Arborist.Tests.Support;

/// <summary>Runs arb's views on XenoAtom's <see cref="TerminalAppDriver"/> while it is alive, each
/// with the next script.</summary>
internal sealed class ViewHost : IDisposable
{
    private readonly Queue<Action<ViewDriver>> _scripts;
    private ExceptionDispatchInfo? _failure;

    public ViewHost(IEnumerable<Action<ViewDriver>> scripts)
    {
        _scripts = new(scripts);
        ArbUi.TestHost = Run;
    }

    public void Dispose() => ArbUi.TestHost = null;

    /// <summary>arb reports any exception as an internal error, so a failed assertion in a script is
    /// kept and thrown again here.</summary>
    public void AssertCompleted()
    {
        _failure?.Throw();
        Assert.IsEmpty(_scripts, "arb did not open every scripted view");
    }

    private void Run(Visual root, ViewLayout layout, Func<TerminalLoopResult> update, bool mouse)
    {
        try
        {
            Assert.IsTrue(_scripts.TryDequeue(out Action<ViewDriver>? script), "arb opened a view the test did not expect");
            TerminalInstance terminal = new(new InMemoryTerminalBackend(new TerminalSize(100, 30)));
            TerminalApp app = new(root, terminal, new TerminalAppOptions { HostKind = TerminalHostKind.Inline, EnableMouse = mouse });
            using TerminalAppDriver driver = new(app);
            driver.Start();
            ViewDriver view = new(driver, layout, update, mouse);
            view.Frame();
            script!(view);
            view.WaitFor(_ => view.Closed, "the script ended but the view did not close");
            driver.Stop();
        }
        catch (Exception error)
        {
            _failure ??= ExceptionDispatchInfo.Capture(error);
            throw;
        }
    }
}

/// <summary>One open view: keys go in, and the rendered screen comes out as text.</summary>
public sealed class ViewDriver
{
    private readonly TerminalAppDriver _driver;
    private readonly ViewLayout _layout;
    private readonly Func<TerminalLoopResult> _update;

    internal ViewDriver(TerminalAppDriver driver, ViewLayout layout, Func<TerminalLoopResult> update, bool mouse)
    {
        _driver = driver;
        MouseEnabled = mouse;
        _layout = layout;
        _update = update;
    }

    public string Screen => _driver.Screen.GetText();

    /// <summary>What the view wrote to the terminal, escape sequences included.</summary>
    public string RawOutput => ((InMemoryTerminalBackend)_driver.Backend).GetOutText();

    public bool MouseEnabled { get; }

    /// <summary>True once the view asked to stop.</summary>
    public bool Closed { get; private set; }

    public void Key(TerminalKey key, int times = 1)
    {
        for (int i = 0; i < times; i++)
        {
            _driver.SendKey(key);
            Frame();
        }
    }

    /// <summary>Types text one key at a time.</summary>
    public void Type(string text)
    {
        foreach (char key in text)
        {
            _driver.SendKey(key);
            Frame();
        }
    }

    public void Resize(int columns, int rows)
    {
        _driver.Resize(columns, rows);
        Settle();
    }

    /// <summary>Runs a few frames, so that work posted during one shows up.</summary>
    public void Settle()
    {
        for (int i = 0; i < 5; i++)
        {
            Frame();
        }
    }

    /// <summary>Runs frames until the screen shows the text; fails the test if it never does.</summary>
    public void WaitFor(string text)
        => WaitFor(screen => screen.Contains(text, StringComparison.Ordinal), $"'{text}' never appeared");

    public void WaitFor(Func<string, bool> condition, string failure)
    {
        long deadline = Environment.TickCount64 + 15000;
        for (Frame(); !condition(Screen); Frame())
        {
            if (Closed || Environment.TickCount64 > deadline)
            {
                Assert.Fail($"{failure}{(Closed ? " before the view closed" : string.Empty)}:{Environment.NewLine}{Screen}");
            }

            // git runs on other threads; its results land on a later frame.
            Thread.Sleep(15);
        }
    }

    public void Shows(string text) => StringAssert.Contains(Screen, text);

    public void Hides(string text) => Assert.IsFalse(Screen.Contains(text, StringComparison.Ordinal), $"'{text}' is shown:{Environment.NewLine}{Screen}");

    /// <summary>One frame of the production loop: the driver handles input and renders, then the
    /// layout and the view's own callback run. Esc is the library's exit gesture in some views.</summary>
    internal void Frame()
    {
        _driver.Tick();
        if (!Closed)
        {
            _layout.Tick();
            Closed = _driver.IsStopRequested || _update() != TerminalLoopResult.Continue;
        }
    }
}
