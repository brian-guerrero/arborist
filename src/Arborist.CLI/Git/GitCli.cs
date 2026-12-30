using System.Diagnostics;
using Arborist.CLI.Errors;

namespace Arborist.CLI.Git;

internal sealed record GitResult(int ExitCode, string StdOut, string StdErr);

internal sealed record TreeInfo(string Branch, int Ahead, int Behind, int DirtyFiles, bool HasUpstream);

internal static class GitCli
{
    private const int LocalTimeoutMs = 2000;
    private const int RemoteTimeoutMs = 5000;
    private const int FetchTimeoutMs = 15000;

    /// <summary>For local reads: git is killed when it takes longer than two seconds.</summary>
    public static GitResult Run(string workingDirectory, params string[] arguments)
        => Run(LocalTimeoutMs, workingDirectory, arguments);

    public static GitResult Run(int timeoutMs, string? workingDirectory, params string[] arguments)
        => Execute(timeoutMs, GitProcess.Kill, workingDirectory, arguments);

    /// <summary>
    /// For local writes, and for reads that a half-finished write depends on: no time limit,
    /// because stopping git halfway can leave a lock file or half a checkout behind. Ctrl+C still
    /// reaches git, which then cleans up after itself.
    /// </summary>
    public static GitResult RunToEnd(string workingDirectory, params string[] arguments)
        => Execute(Timeout.Infinite, GitProcess.Kill, workingDirectory, arguments);

    /// <summary>For network calls, which could wait forever: git is asked to stop after the time
    /// limit, so that it removes its lock and temporary files.</summary>
    public static GitResult RunNetwork(int timeoutMs, string? workingDirectory, params string[] arguments)
        => Execute(timeoutMs, GitProcess.Stop, workingDirectory, arguments);

    /// <summary>The line of git's stderr that says what went wrong. Progress and hints surround
    /// it, and a progress line that ends in a carriage return shares its line.</summary>
    public static string ErrorLine(string stderr)
    {
        string[] lines = stderr.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.FirstOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal) || l.StartsWith("error:", StringComparison.Ordinal))
            ?? lines.LastOrDefault()
            ?? "git exited with an error";
    }

    private static GitResult Execute(int timeoutMs, Action<Process> stop, string? workingDirectory, string[] arguments)
    {
        ProcessStartInfo startInfo = new("git")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["GIT_EDITOR"] = "true";
        startInfo.Environment["GIT_SEQUENCE_EDITOR"] = "true";

        using Process process = Process.Start(startInfo)
            ?? throw new ArbException("git-failed", "Could not start git.", "Install git 2.30 or newer and make sure it is on PATH.", 5);

        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutMs))
        {
            stop(process);
            throw new ArbException(
                "git-failed",
                $"git {string.Join(' ', arguments)} timed out after {timeoutMs} ms.",
                "Check the repository or network connection, then try again.",
                5);
        }

        return new GitResult(process.ExitCode, stdout.Result.Trim(), stderr.Result.Trim());
    }

    public static string ResolveLocalRepoRoot(string path)
    {
        if (!Directory.Exists(path))
        {
            throw new ArbException(
                "repo-missing",
                $"'{path}' does not exist or is not a directory.",
                "Pass the path to an existing git clone, or a git URL.",
                7);
        }

        GitResult result = Run(path, "rev-parse", "--show-toplevel");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
        {
            throw new ArbException(
                "repo-missing",
                $"'{path}' is not a git repository.",
                "Pass the path to an existing git clone, or a git URL.",
                7);
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(result.StdOut));
    }

    /// <summary>Detects the default branch from local git refs only; never touches the network.</summary>
    public static string DetectLocalDefaultBranch(string repoRoot)
    {
        GitResult originHead = Run(repoRoot, "symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD");
        if (originHead.ExitCode == 0 && TryNormalizeRemoteHead(originHead.StdOut, out string? originBranch))
        {
            return originBranch;
        }

        GitResult remoteHeads = Run(repoRoot, "for-each-ref", "--format=%(refname:short)", "refs/remotes/*/HEAD");
        if (remoteHeads.ExitCode == 0)
        {
            foreach (string line in remoteHeads.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryNormalizeRemoteHead(line, out string? branch))
                {
                    return branch;
                }
            }
        }

        GitResult current = Run(repoRoot, "symbolic-ref", "--quiet", "--short", "HEAD");
        if (current.ExitCode == 0 && IsValidBranchName(current.StdOut))
        {
            return current.StdOut;
        }

        GitResult initDefault = Run(repoRoot, "config", "--get", "init.defaultBranch");
        if (initDefault.ExitCode == 0 && IsValidBranchName(initDefault.StdOut))
        {
            GitResult exists = Run(repoRoot, "show-ref", "--verify", "--quiet", $"refs/heads/{initDefault.StdOut}");
            if (exists.ExitCode == 0)
            {
                return initDefault.StdOut;
            }
        }

        GitResult localBranches = Run(repoRoot, "for-each-ref", "--format=%(refname:short)", "refs/heads");
        if (localBranches.ExitCode == 0)
        {
            foreach (string line in localBranches.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IsValidBranchName(line))
                {
                    return line;
                }
            }
        }

        throw new ArbException(
            "git-failed",
            $"Could not determine the default branch for '{repoRoot}'.",
            "Create a commit on a branch or set the remote HEAD, then run arb forest add again.",
            5);
    }

    public static string DetectRemoteDefaultBranch(string url)
    {
        GitResult result = RunNetwork(RemoteTimeoutMs, null, "ls-remote", "--symref", url, "HEAD");
        if (result.ExitCode == 0)
        {
            foreach (string line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith("ref: refs/heads/", StringComparison.Ordinal) && line.EndsWith("\tHEAD", StringComparison.Ordinal))
                {
                    string branch = line["ref: refs/heads/".Length..^"\tHEAD".Length];
                    if (IsValidBranchName(branch))
                    {
                        return branch;
                    }
                }
            }
        }

        throw new ArbException(
            "git-failed",
            $"Could not detect the default branch of '{url}'.",
            "Verify the URL is reachable, or register a local clone instead.",
            5);
    }

    public static string? GetRemoteUrl(string repoRoot)
    {
        GitResult remotes = Run(repoRoot, "remote");
        if (remotes.ExitCode != 0)
        {
            return null;
        }

        string[] names = remotes.StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? fallback = null;
        foreach (string name in names)
        {
            GitResult url = Run(repoRoot, "remote", "get-url", name);
            if (url.ExitCode != 0 || string.IsNullOrWhiteSpace(url.StdOut))
            {
                continue;
            }

            if (DetectProvider(url.StdOut) != "none")
            {
                return url.StdOut;
            }

            if (string.Equals(name, "origin", StringComparison.OrdinalIgnoreCase) || fallback is null)
            {
                fallback = url.StdOut;
            }
        }

        return fallback;
    }

    public static string DetectProvider(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return "none";
        }

        string? host = ExtractHost(remoteUrl);
        if (host is null)
        {
            return "none";
        }

        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || host.Equals("ghe.com", StringComparison.OrdinalIgnoreCase))
        {
            return "github";
        }

        if (host.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
        {
            return "gitlab";
        }

        if (host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("ssh.dev.azure.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("visualstudio.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
        {
            return "azure";
        }

        return "none";
    }

    public static bool IsGitUrl(string input)
    {
        foreach (string scheme in new[] { "https://", "http://", "ssh://", "git://", "file://" })
        {
            if (input.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // SCP-like syntax: [user@]host:path
        int colon = input.IndexOf(':');
        int slash = input.IndexOf('/');
        if (colon <= 0
            || (slash >= 0 && colon > slash)
            || input.Contains('\\')
            || input.Contains('\n'))
        {
            return false;
        }

        string hostPart = input[..colon];
        int at = hostPart.LastIndexOf('@');
        if (at >= 0)
        {
            hostPart = hostPart[(at + 1)..];
        }

        return hostPart.Length > 0 && hostPart.Contains('.') && !hostPart.Contains(' ');
    }

    public static string ResolveStartPoint(string repoRoot, string defaultBranch)
    {
        GitResult remoteBranch = Run(repoRoot, "show-ref", "--verify", "--quiet", $"refs/remotes/origin/{defaultBranch}");
        return remoteBranch.ExitCode == 0 ? $"origin/{defaultBranch}" : defaultBranch;
    }

    /// <summary>Adds a worktree on a new branch. --no-track, because git would otherwise make a
    /// remote start point such as origin/main the new branch's upstream.</summary>
    public static GitResult WorktreeAdd(string repoRoot, string worktreePath, string branch, string startPoint)
        => RunToEnd(repoRoot, "worktree", "add", "--no-track", "-b", branch, worktreePath, startPoint);

    /// <summary>Tells git where a worktree is after its folder was moved.</summary>
    public static GitResult WorktreeRepair(string repoRoot, string worktreePath)
        => RunToEnd(repoRoot, "worktree", "repair", worktreePath);

    public static GitResult WorktreeRemove(string repoRoot, string worktreePath)
        => RunToEnd(repoRoot, "worktree", "remove", worktreePath);

    public static GitResult DeleteBranch(string repoRoot, string branch)
        => RunToEnd(repoRoot, "branch", "-D", branch);

    public static bool TreeHasChanges(string treePath)
    {
        GitResult result = Run(treePath, "status", "--porcelain", "--untracked-files=normal");
        return result.ExitCode != 0 || result.StdOut.Length > 0;
    }

    /// <summary>A fetch that takes too long counts as failed, so a sync goes on to its next tree.</summary>
    public static GitResult Fetch(string treePath)
    {
        try
        {
            return RunNetwork(FetchTimeoutMs, treePath, "fetch", "--prune");
        }
        catch (ArbException error)
        {
            return new GitResult(-1, string.Empty, error.Message);
        }
    }

    /// <summary>
    /// Reads branch, ahead/behind, and dirty file count with local git only. Without an upstream
    /// (or when it is gone), ahead counts the commits that are on neither the base branch nor any
    /// remote branch, and behind compares with the base branch.
    /// </summary>
    public static TreeInfo? ReadTreeInfo(string treePath, string? baseBranch = null)
    {
        if (!Directory.Exists(treePath))
        {
            return null;
        }

        GitResult result = Run(treePath, "status", "--porcelain=v1", "--branch", "--untracked-files=normal");
        if (result.ExitCode != 0)
        {
            return null;
        }

        string[] lines = result.StdOut.Split('\n');
        string header = lines.Length > 0 ? lines[0] : string.Empty;
        string branch = "HEAD (detached)";
        int ahead = 0;
        int behind = 0;
        bool hasUpstream = false;

        if (header.StartsWith("## ", StringComparison.Ordinal))
        {
            string rest = header[3..];
            int sep = rest.IndexOf("...", StringComparison.Ordinal);
            if (sep >= 0)
            {
                hasUpstream = !rest.EndsWith("[gone]", StringComparison.Ordinal);
                branch = rest[..sep];
                int bracket = rest.IndexOf('[', sep);
                if (bracket >= 0)
                {
                    string counts = rest[bracket..];
                    foreach (string part in counts.Split(',', StringSplitOptions.TrimEntries))
                    {
                        string trimmed = part.TrimStart('[').TrimEnd(']');
                        if (trimmed.StartsWith("ahead ", StringComparison.Ordinal)
                            && int.TryParse(trimmed["ahead ".Length..], out int a))
                        {
                            ahead = a;
                        }
                        else if (trimmed.StartsWith("behind ", StringComparison.Ordinal)
                            && int.TryParse(trimmed["behind ".Length..], out int b))
                        {
                            behind = b;
                        }
                    }
                }
            }
            else
            {
                int space = rest.IndexOf(' ');
                branch = space >= 0 ? rest[..space] : rest;
                if (branch == "HEAD")
                {
                    branch = "HEAD (detached)";
                }
            }
        }

        int dirty = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length > 0)
            {
                dirty++;
            }
        }

        if (!hasUpstream && !string.IsNullOrWhiteSpace(baseBranch))
        {
            string baseRef = ResolveStartPoint(treePath, baseBranch);
            GitResult counts = Run(treePath, "rev-list", "--left-right", "--count", $"{baseRef}...HEAD");
            if (counts.ExitCode == 0)
            {
                string[] parts = counts.StdOut.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2
                    && int.TryParse(parts[0], out int left)
                    && int.TryParse(parts[1], out int right))
                {
                    ahead = right;
                    behind = left;
                }
            }

            // Commits beyond the base may still be pushed: with a plain git push origin <branch>,
            // or as part of a remote start point.
            if (ahead > 0)
            {
                GitResult unpushed = Run(treePath, "rev-list", "--count", "HEAD", "--not", baseRef, "--remotes");
                if (unpushed.ExitCode == 0 && int.TryParse(unpushed.StdOut, out int count))
                {
                    ahead = count;
                }
            }
        }

        return new TreeInfo(branch, ahead, behind, dirty, hasUpstream);
    }

    public static bool IsAncestor(string repoRoot, string ancestor, string descendant)
        => Run(repoRoot, "merge-base", "--is-ancestor", ancestor, descendant).ExitCode == 0;

    /// <summary>
    /// AC-P1: true when a branch never carried work of its own, so it must not be offered as a
    /// `merged` prune candidate: its reflog shows nothing but its creation (no commit, rebase,
    /// pull, merge, amend, or cherry-pick ever advanced it), and its tip still sits on the
    /// default branch's first-parent chain, so it is an old tip of the default branch rather
    /// than work that landed through a merge. Conservative everywhere: a missing reflog, an
    /// unreadable chain, or an off-chain tip reports false, so genuinely merged branches are
    /// never mistaken for empty ones. An untouched grove can still become a candidate through
    /// `stale`, a provider PR, or by ticking it manually in the review.
    /// </summary>
    public static bool IsZeroCommitBranch(string? repoRoot, string branch, string defaultBranch)
    {
        if (string.IsNullOrEmpty(repoRoot) || !Directory.Exists(repoRoot)
            || string.IsNullOrWhiteSpace(branch) || branch.StartsWith("HEAD", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(defaultBranch))
        {
            return false;
        }

        GitResult reflog = Run(repoRoot, "reflog", "show", "--format=%H %gs", branch);
        if (reflog.ExitCode != 0)
        {
            return false;
        }

        string[] entries = reflog.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            return false;
        }

        // The first entry's new oid is the current tip.
        int space = entries[0].IndexOf(' ');
        string tip = space > 0 ? entries[0][..space] : entries[0];

        foreach (string entry in entries)
        {
            int subjectAt = entry.IndexOf(' ');
            string subject = subjectAt >= 0 ? entry[(subjectAt + 1)..] : string.Empty;
            if (subject.Contains("commit", StringComparison.Ordinal)
                || subject.Contains("rebase", StringComparison.Ordinal)
                || subject.Contains("pull", StringComparison.Ordinal)
                || subject.Contains("merge", StringComparison.Ordinal)
                || subject.Contains("amend", StringComparison.Ordinal)
                || subject.Contains("cherry", StringComparison.Ordinal))
            {
                return false;
            }
        }

        // The tip must be an old tip of the default branch, not a branch tip that entered the
        // default history as a merge commit's second parent. Fresh branches sit near the top
        // of the chain; anything older than the window is treated as carrying work (it would
        // be a stale candidate anyway).
        string baseRef = ResolveStartPoint(repoRoot, defaultBranch);
        GitResult chain = Run(repoRoot, "rev-list", "--first-parent", "-n", "500", baseRef);
        if (chain.ExitCode != 0)
        {
            return false;
        }

        foreach (string commit in chain.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(commit, tip, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static DateTimeOffset? LastCommitTime(string treePath)
    {
        GitResult result = Run(treePath, "log", "-1", "--format=%ct");
        return result.ExitCode == 0 && long.TryParse(result.StdOut, out long unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : null;
    }

    public static string NameFromUrl(string url)
    {
        string trimmed = url.TrimEnd('/', '\\');
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        int separator = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf(':'));
        string name = separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
        if (string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArbException(
                "bad-usage",
                $"Could not derive a repository name from '{url}'.",
                "Pass --name <name> to choose one explicitly.",
                2);
        }

        return name;
    }

    private static string? ExtractHost(string remoteUrl)
    {
        if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out Uri? uri) && !string.IsNullOrEmpty(uri.Host))
        {
            return uri.Host;
        }

        int colon = remoteUrl.IndexOf(':');
        if (colon <= 0)
        {
            return null;
        }

        string hostPart = remoteUrl[..colon];
        int at = hostPart.LastIndexOf('@');
        if (at >= 0)
        {
            hostPart = hostPart[(at + 1)..];
        }

        return hostPart.Contains('/') || hostPart.Contains(' ') ? null : hostPart;
    }

    private static bool TryNormalizeRemoteHead(string value, out string branch)
    {
        branch = string.Empty;
        if (!IsValidBranchName(value))
        {
            return false;
        }

        int slash = value.IndexOf('/');
        if (slash < 0 || slash == value.Length - 1)
        {
            return false;
        }

        branch = value[(slash + 1)..];
        return IsValidBranchName(branch);
    }

    private static bool IsValidBranchName(string value)
        => !string.IsNullOrWhiteSpace(value)
            && !value.Contains(' ')
            && !value.Contains('\t')
            && !value.Contains('\n')
            && value != "HEAD";
}
