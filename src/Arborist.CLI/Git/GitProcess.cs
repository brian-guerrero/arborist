using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Arborist.CLI.Git;

/// <summary>Ends a git process that ran out of time.</summary>
internal static class GitProcess
{
    private const int SigTerm = 15;
    private const int GraceMs = 3000;

    [DllImport("libc")]
    private static extern int kill(int pid, int signal);

    public static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited between the timeout check and Kill.
        }
    }

    /// <summary>
    /// Asks git and everything it started to stop, and kills them when they do not. git removes
    /// its lock and temporary files on SIGTERM, but leaves its ssh or http helper running, which
    /// could go on asking for a password on the terminal. Windows has no such signal.
    /// </summary>
    public static void Stop(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (int pid in Descendants(process.Id).Append(process.Id))
            {
                _ = kill(pid, SigTerm);
            }

            if (process.WaitForExit(GraceMs))
            {
                return;
            }
        }

        Kill(process);
    }

    /// <summary>The processes below one, from POSIX ps; none when ps is not installed.</summary>
    private static List<int> Descendants(int root)
    {
        List<(int Pid, int Parent)> all = [];
        try
        {
            using Process ps = Process.Start(new ProcessStartInfo("ps", ["-A", "-o", "pid=,ppid="])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            foreach (string line in ps.StandardOutput.ReadToEnd().Split('\n'))
            {
                string[] ids = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (ids.Length == 2 && int.TryParse(ids[0], out int pid) && int.TryParse(ids[1], out int parent))
                {
                    all.Add((pid, parent));
                }
            }
        }
        catch (Win32Exception)
        {
            return [];
        }

        List<int> found = [root];
        for (int i = 0; i < found.Count; i++)
        {
            found.AddRange(all.Where(p => p.Parent == found[i]).Select(p => p.Pid));
        }

        return found[1..];
    }
}
