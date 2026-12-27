using System.Text.Json.Serialization;
using Arborist.CLI.State;

namespace Arborist.CLI.Output;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ForestDocument))]
[JsonSerializable(typeof(AddResult))]
[JsonSerializable(typeof(ForestListResult))]
[JsonSerializable(typeof(InitResult))]
[JsonSerializable(typeof(StatusResult))]
[JsonSerializable(typeof(PathResult))]
[JsonSerializable(typeof(SimpleResult))]
[JsonSerializable(typeof(MetaResult))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(ErrorResult))]
internal partial class ArboristJsonContext : JsonSerializerContext;
