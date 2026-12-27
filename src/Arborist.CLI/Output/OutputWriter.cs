using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Arborist.CLI.Errors;

namespace Arborist.CLI.Output;

internal static class OutputWriter
{
    public static void WriteJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(value, typeInfo));
    }

    public static void WriteError(ArbException error, bool json)
    {
        if (json)
        {
            WriteJson(
                new ErrorResult
                {
                    Error = new ErrorBody
                    {
                        Code = error.Code,
                        Message = error.Message,
                        Hint = error.Hint,
                    },
                },
                ArboristJsonContext.Default.ErrorResult);
        }
        else
        {
            Console.Error.WriteLine($"arb: {error.Message}");
            Console.Error.WriteLine($"hint: {error.Hint}");
        }
    }

    public static void WriteMessage(string message, bool quiet)
    {
        if (!quiet)
        {
            Console.Error.WriteLine(message);
        }
    }
}
