using System.Text.Json.Serialization;

namespace SmartPipe.Consumers.Http;

internal sealed record ConsumerOrder(int Id, string Name);

[JsonSerializable(typeof(ConsumerOrder))]
[JsonSerializable(typeof(int))]
internal sealed partial class ConsumerJsonContext : JsonSerializerContext;
