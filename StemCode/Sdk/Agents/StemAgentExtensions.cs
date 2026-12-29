using System.Text.Json.Serialization.Metadata;

namespace StemCode.Sdk;

/// <summary>Convenience helpers for <see cref="IStemAgent"/>.</summary>
public static partial class StemAgentExtensions
{
    /// <summary>
    /// Runs a request whose answer must be a <typeparamref name="T"/>. A JSON
    /// Schema is derived from <paramref name="typeInfo"/>, the answer is
    /// validated against it, and the result is deserialized. Uses source
    /// generated metadata, so it is trimming and AOT safe.
    /// </summary>
    public static async Task<StemResponse<T>> RunAsync<T>(
        this IStemAgent agent,
        StemRequest request,
        JsonTypeInfo<T> typeInfo,
        StemSession? session = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(typeInfo);

        StemRunOptions options = (request.Options ?? new StemRunOptions()) with
        {
            ResponseSchema = StemStructuredOutput.CreateSchema(typeInfo)
        };
        StemResponse response = await agent
            .RunAsync(request with { Options = options }, session, cancellationToken)
            .ConfigureAwait(false);
        return new StemResponse<T>(response, response.Deserialize(typeInfo));
    }

    /// <summary>Runs a plain-text prompt.</summary>
    public static Task<StemResponse> RunAsync(
        this IStemAgent agent,
        string prompt,
        StemSession? session = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.RunAsync(new StemRequest(prompt), session, cancellationToken);
    }
}
