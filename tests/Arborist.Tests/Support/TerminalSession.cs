using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Arborist.Tests.Support;

/// <summary>A bash command line on a real pseudo-terminal, which util-linux's `script` provides:
/// for the shell wrapper and for the terminal's own settings, which no in-memory terminal has.</summary>
public sealed class TerminalSession : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _output = new();
    private readonly Task _reader;
    private int _seen;

    internal TerminalSession(ProcessStartInfo startInfo)
    {
        _process = Process.Start(startInfo)!;
        _reader = Task.Run(async () =>
        {
            char[] buffer = new char[4096];
            for (int read; (read = await _process.StandardOutput.ReadAsync(buffer)) > 0;)
            {
                lock (_output)
                {
                    _output.Append(buffer, 0, read);
                }
            }
        });
    }

    public string Output
    {
        get
        {
            lock (_output)
            {
                return _output.ToString();
            }
        }
    }

    /// <summary>Waits for text the terminal printed since the last <see cref="Type"/>.</summary>
    public async Task WaitFor(string text)
    {
        for (long deadline = Environment.TickCount64 + 15000; !Output[_seen..].Contains(text, StringComparison.Ordinal);)
        {
            Assert.IsTrue(Environment.TickCount64 < deadline, $"'{text}' never appeared: {Output}");
            await Task.Delay(20);
        }

        // The text can show up just before the view starts to read keys.
        await Task.Delay(200);
    }

    public void Type(string keys)
    {
        _seen = Output.Length;
        _process.StandardInput.Write(keys);
        _process.StandardInput.Flush();
    }

    /// <summary>Waits for the command line to end and returns everything it printed.</summary>
    public async Task<string> Finish()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        try
        {
            await _process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("the command did not end: " + Output);
        }

        await _reader;
        return Output;
    }

    /// <summary>The value of a "NAME:value" line in the output.</summary>
    public string Value(string name) => Regex.Match(Output, name + ":([^\\s]*)").Groups[1].Value;

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        _process.Dispose();
    }
}
