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

    public string Code { get; }

    public string Hint { get; }

    public int ExitCode { get; }
}
