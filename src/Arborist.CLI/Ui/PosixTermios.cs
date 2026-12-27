using System.Runtime.InteropServices;

namespace Arborist.CLI.Ui;

/// <summary>
/// AC-Q7 safety net for interactive views: snapshots the terminal's termios settings before a
/// view runs and re-applies them when it ends. The UI library restores its own raw-mode
/// scopes, but if that cleanup leaks the user's shell would be left without echo or line
/// editing, so arb restores the tty unconditionally on every exit path.
/// </summary>
internal static class PosixTermios
{
    private const int StdIn = 0;
    private const int Tcsanow = 0;

    // Opaque buffer: the kernel reads and writes only its own struct termios (60 bytes on
    // Linux, 72 on macOS), so one 128-byte blob covers every supported Unix unchanged.
    private const int BufferSize = 128;

    [DllImport("libc", SetLastError = true)]
    private static extern int tcgetattr(int fd, byte[] settings);

    [DllImport("libc", SetLastError = true)]
    private static extern int tcsetattr(int fd, int optionalActions, byte[] settings);

    /// <summary>Captures the current termios settings of stdin, or null when unavailable.</summary>
    public static byte[]? Snapshot()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            byte[] settings = new byte[BufferSize];
            return tcgetattr(StdIn, settings) == 0 ? settings : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Re-applies settings captured by <see cref="Snapshot" />.</summary>
    public static void Restore(byte[]? settings)
    {
        if (settings is null || OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            tcsetattr(StdIn, Tcsanow, settings);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // The library's own scopes remain the primary restore path.
        }
    }
}
