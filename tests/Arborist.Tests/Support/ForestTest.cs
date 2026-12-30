using System.Diagnostics;
using System.Text.Json.Nodes;

using Arborist.CLI.Forest;

namespace Arborist.Tests.Support;

/// <summary>What one arb run produced. stdout and stderr stay apart because arb's contract is
/// machine output on stdout and human output on stderr (AC-A1).</summary>
public sealed record CliResult(int ExitCode, string StdOut, string StdErr)
{
    public string Output => StdOut + StdErr;

    public JsonNode Json => JsonNode.Parse(StdOut) ?? throw new AssertFailedException("arb printed no JSON: " + Output);

    /// <summary>The value at a path such as "error.code" or "groves[0].trees[1].repo" as text, or
    /// null when absent.</summary>
    public string? Text(string path)
    {
        JsonNode? node = Json;
        foreach (string part in path.Replace("[", ".[", StringComparison.Ordinal).Split('.'))
        {
            node = part.StartsWith('[') ? node?[int.Parse(part.Trim('[', ']'), null)] : node?[part];
        }

        return node?.ToString();
    }

    /// <summary>True when a warning contains the text.</summary>
    public bool Warns(string text)
        => Json["warnings"]!.AsArray().Any(w => w!.ToString().Contains(text, StringComparison.Ordinal));
}

/// <summary>
/// A test with its own throwaway forest: a home, a config, "origin" remotes with clones, and
/// stand-ins for gh, herdr, and the editors ahead of PATH, so nothing reaches the real desktop,
/// the real forest, or a real herdr session. <see cref="RunCli"/> runs arb as a process;
/// <see cref="RunView"/> runs it in-process with its interactive views on an in-memory terminal.
/// </summary>
public abstract class ForestTest
{
    protected string Root { get; } = Path.Combine(Path.GetTempPath(), "arb-tests." + Guid.NewGuid().ToString("N"));

    protected string Home => Path.Combine(Root, "home");

    protected string ArboristHome => Path.Combine(Root, "config");

    protected string ConfigPath => Path.Combine(ArboristHome, "config.toml");

    protected string Forest => Path.Combine(Root, "forest");

    protected string Src => Path.Combine(Root, "src");

    protected string Stubs => Path.Combine(Root, "stubs");

    /// <summary>The environment arb and git run with, on top of the test's own; null removes a
    /// variable. Tests may change it before a run.</summary>
    protected Dictionary<string, string?> Variables { get; } = [];

    /// <summary>The published AOT binary to test when ARB names one, else null (arb.dll is used).</summary>
    protected static string? PublishedBinary => Environment.GetEnvironmentVariable("ARB") is { Length: > 0 } arb ? arb : null;

    protected static string ArbDll => typeof(ForestAdd).Assembly.Location;

    [TestInitialize]
    public void CreateForest()
    {
        foreach (string directory in new[] { Home, ArboristHome, Src, Stubs })
        {
            Directory.CreateDirectory(directory);
        }

        WriteConfig();
        foreach (string editor in new[] { "code", "code-insiders", "zed", "zeditor", "rider", "devenv", "xdg-open" })
        {
            InstallStub(editor, "exit 0");
        }

        InstallStub("gh", "echo '[]'");
        InstallStub("herdr", """
            echo '{"error":{"code":"server_not_running","message":"no server"}}'
            exit 1
            """);

        // HERDR_SOCKET_PATH, set in every herdr pane, wins over HERDR_SESSION, so all of herdr's
        // variables go, and so do the ones that lead to the desktop.
        foreach (string name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(n => n.StartsWith("HERDR_", StringComparison.Ordinal)))
        {
            Variables[name] = null;
        }

        foreach (string name in new[] { "DISPLAY", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS", "ARB_RESULT_FILE", "NO_COLOR", "GIT_DIR", "GIT_WORK_TREE" })
        {
            Variables[name] = null;
        }

        Variables["HOME"] = Home;
        Variables["ARBORIST_HOME"] = ArboristHome;
        Variables["XDG_CONFIG_HOME"] = Path.Combine(Home, ".config");
        Variables["GIT_CONFIG_NOSYSTEM"] = "1";
        Variables["HERDR_SESSION"] = "arb-tests-off";
        Variables["TERM"] = "xterm-256color";
        Variables["PATH"] = Stubs + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
    }

    [TestCleanup]
    public void DeleteForest() => Directory.Delete(Root, recursive: true);

    /// <summary>Runs arb the way a script does: its own process, with stdin closed.</summary>
    protected Task<CliResult> RunCli(params string[] args) => RunCliIn(Root, args);

    protected Task<CliResult> RunCliIn(string directory, params string[] args)
        => PublishedBinary is { } binary ? Execute(directory, binary, args) : Execute(directory, "dotnet", [ArbDll, .. args]);

    /// <summary>
    /// Runs arb in-process as if on a terminal. Each view it opens is handed to the next script;
    /// a view that has no script, or that is still open when its script ends, fails the test.
    /// </summary>
    protected CliResult RunView(string[] args, params Action<ViewDriver>[] views)
    {
        Dictionary<string, string?> previous = Variables.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        (TextWriter stdout, TextWriter stderr) = (Console.Out, Console.Error);
        using StringWriter capturedOut = new();
        using StringWriter capturedError = new();
        using ViewHost host = new(views);
        SetEnvironment(Variables);
        Console.SetOut(capturedOut);
        Console.SetError(capturedError);
        int exitCode;
        try
        {
            exitCode = (int)typeof(ForestAdd).Assembly.EntryPoint!.Invoke(null, [args])!;
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            SetEnvironment(previous);
        }

        host.AssertCompleted();
        return new CliResult(exitCode, capturedOut.ToString(), capturedError.ToString());

        static void SetEnvironment(Dictionary<string, string?> variables)
        {
            foreach ((string name, string? value) in variables)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    /// <summary>Starts a bash command line, with arb on its PATH, on a real terminal.</summary>
    protected TerminalSession OpenTerminal(string command)
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The real-terminal tests use util-linux's script.");
        }

        InstallArb();
        Variables["SHELL"] = "/bin/bash";
        return new TerminalSession(StartInfo(Root, "script", "--quiet", "--command", "stty cols 100 rows 30; " + command, "/dev/null"));
    }

    /// <summary>Puts an arb command ahead of PATH for the shells and scripts a test starts.</summary>
    protected void InstallArb()
        => InstallStub("arb", PublishedBinary is { } binary ? $"exec '{binary}' \"$@\"" : $"exec dotnet '{ArbDll}' \"$@\"");

    protected ProcessStartInfo StartInfo(string directory, string file, params string[] args)
    {
        ProcessStartInfo startInfo = new(file, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory,
        };
        foreach ((string name, string? value) in Variables)
        {
            startInfo.Environment[name] = value;
            if (value is null)
            {
                startInfo.Environment.Remove(name);
            }
        }

        return startInfo;
    }

    protected async Task<CliResult> Execute(string directory, string file, params string[] args)
    {
        using Process process = Process.Start(StartInfo(directory, file, args))!;
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new CliResult(process.ExitCode, await stdout, await stderr);
    }

    /// <summary>Runs git and returns its trimmed output; a failure fails the test.</summary>
    protected string Git(string directory, params string[] args)
    {
        CliResult result = Execute(directory, "git", args).GetAwaiter().GetResult();
        Assert.AreEqual(0, result.ExitCode, $"git {string.Join(' ', args)}: {result.Output}");
        return result.StdOut.Trim();
    }

    /// <summary>A bare "origin" and a clone of it with one pushed commit on main.</summary>
    protected void MakeRepo(string name, string? providerRemote = null)
    {
        string origin = Path.Combine(Root, "remotes", name + ".git");
        string clone = SourcePath(name);
        Git(Root, "init", "-q", "-b", "main", "--bare", origin);
        Git(Root, "clone", "-q", origin, clone);
        Git(clone, "config", "user.name", "test");
        Git(clone, "config", "user.email", "test@example.com");
        CommitFile(clone, "README.md", name, "init " + name);
        Git(clone, "push", "-q", "-u", "origin", "main");
        Git(clone, "remote", "set-head", "origin", "-a");
        if (providerRemote is not null)
        {
            // The provider comes from this URL; fetch and push keep using the local origin.
            Git(clone, "remote", "add", "provider", providerRemote);
        }
    }

    /// <summary>Makes repositories and registers them in the forest.</summary>
    protected async Task AddRepos(params string[] names)
    {
        foreach (string name in names)
        {
            MakeRepo(name);
            CliResult added = await RunCli("forest", "add", SourcePath(name), "--json");
            Assert.AreEqual(0, added.ExitCode, added.Output);
        }
    }

    protected async Task<CliResult> NewGrove(string key, string repos = "repo-a")
    {
        CliResult created = await RunCli("new", key, "--repos", repos, "--json");
        Assert.AreEqual(0, created.ExitCode, created.Output);
        return created;
    }

    /// <summary>Appends a line to a file and commits it.</summary>
    protected void CommitFile(string directory, string file, string line, string message)
    {
        File.AppendAllText(Path.Combine(directory, file), line + "\n");
        Git(directory, "add", file);
        Git(directory, "commit", "-qm", message);
    }

    /// <summary>Commits work in a grove's tree and merges it into main in the source clone, so the
    /// tree becomes a clean `merged` prune candidate.</summary>
    protected void MergeGroveIntoMain(string grove, string repo)
    {
        CommitFile(TreePath(grove, repo), "README.md", "work", grove + " work");
        Git(SourcePath(repo), "merge", "-q", "--no-ff", grove, "-m", "merge " + grove);
        Git(SourcePath(repo), "push", "-q", "origin", "main");
    }

    protected string GrovePath(string grove) => Path.Combine(Forest, grove);

    protected string TreePath(string grove, string repo) => Path.Combine(Forest, grove, repo);

    protected string SourcePath(string repo) => Path.Combine(Src, repo);

    protected void WriteConfig(string extra = "")
        => File.WriteAllText(ConfigPath, $$"""
            schema_version = 1

            [forest]
            root = "{{Forest}}"

            [groves]
            folder_slug = false
            branch_pattern = "{key}"
            stale_days = 30

            {{extra}}
            """);

    protected void EditConfig(string from, string to)
    {
        string text = File.ReadAllText(ConfigPath);
        StringAssert.Contains(text, from);
        File.WriteAllText(ConfigPath, text.Replace(from, to, StringComparison.Ordinal));
    }

    /// <summary>Writes an executable sh script to a directory (the stand-ins' one by default).</summary>
    protected string InstallStub(string name, string script, string? directory = null)
    {
        string path = Path.Combine(directory ?? Stubs, name);
        File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
        File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
        return path;
    }
}
