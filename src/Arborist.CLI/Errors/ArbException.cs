namespace Arborist.CLI.Errors;

internal sealed class ArbException : Exception
{
    public ArbException(string code, string message, string hint, int exitCode)
        : base(message)
    {
        Code = code;
        Hint = hint;
        ExitCode = exitCode;
    }

    /// <summary>The arb error behind an exception: itself, or the first one that a parallel loop
    /// wrapped. Null for any other exception.</summary>
    public static ArbException? From(Exception error)
        => error as ArbException
            ?? (error as AggregateException)?.Flatten().InnerExceptions.OfType<ArbException>().FirstOrDefault();

    public string Code { get; }

    public string Hint { get; }

    public int ExitCode { get; }
}
