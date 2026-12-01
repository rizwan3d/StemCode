using System.Text.Json.Serialization;

namespace StemCode.Infrastructure.Mcp;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(McpOAuthTokens))]
internal sealed partial class McpOAuthJsonContext : JsonSerializerContext;
