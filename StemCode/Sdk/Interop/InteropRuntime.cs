using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StemCode.Sdk.Interop;

/// <summary>Raised when a callback implemented in the host language (Python, JavaScript) fails.</summary>
internal sealed class InteropCallbackException(string message, string? errorType) : Exception(message)
{
    public string? ErrorType { get; } = errorType;
}

/// <summary>
/// Process-wide state shared by the language bindings: the callback dispatcher,
/// the handle table that maps ids to .NET objects, and pending middleware
/// continuations.
/// </summary>
internal static class InteropRuntime
{
    private static readonly ConcurrentDictionary<string, object> Handles = new(StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<object, string> HandleIds = new();
    private static readonly ConcurrentDictionary<string, Func<JsonObject, Task<JsonNode?>>> Continuations = new(StringComparer.Ordinal);
    private static Func<string, Task<string>>? s_dispatcher;

    public static void SetDispatcher(Func<string, Task<string>> dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        Volatile.Write(ref s_dispatcher, dispatcher);
    }

    // --- Handles ---------------------------------------------------------

    /// <summary>Returns the handle id of <paramref name="value"/>, registering it when needed.</summary>
    public static string Register(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (HandleIds)
        {
            if (HandleIds.TryGetValue(value, out string? existing) && Handles.ContainsKey(existing))
            {
                return existing;
            }

            string id = "h" + Guid.NewGuid().ToString("N");
            HandleIds.AddOrUpdate(value, id);
            Handles[id] = value;
            return id;
        }
    }

    public static bool IsRegistered(object value)
    {
        lock (HandleIds)
        {
            return HandleIds.TryGetValue(value, out string? id) && Handles.ContainsKey(id);
        }
    }

    public static T Resolve<T>(string? handle)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new ArgumentException($"A {typeof(T).Name} handle is required.");
        }

        if (!Handles.TryGetValue(handle, out object? value))
        {
            throw new ObjectDisposedException(typeof(T).Name, $"Handle '{handle}' does not exist or was released.");
        }

        return value as T
            ?? throw new ArgumentException($"Handle '{handle}' is a {value.GetType().Name}, not a {typeof(T).Name}.");
    }

    public static T Resolve<T>(JsonNode? args, string name)
        where T : class
    {
        return Resolve<T>(InteropJson.Str(args, name));
    }

    public static T? ResolveOptional<T>(JsonNode? args, string name)
        where T : class
    {
        string? handle = InteropJson.Str(args, name);
        return handle is null ? null : Resolve<T>(handle);
    }

    public static object? Release(string handle)
    {
        return Handles.TryRemove(handle, out object? value) ? value : null;
    }

    // --- Callbacks -------------------------------------------------------

    /// <summary>Invokes a callback registered by the host language and returns its result.</summary>
    public static async Task<JsonNode?> CallAsync(string callbackId, string kind, JsonObject args)
    {
        Func<string, Task<string>> dispatcher = Volatile.Read(ref s_dispatcher)
            ?? throw new InvalidOperationException("No StemCode callback dispatcher is registered.");

        JsonObject message = new()
        {
            ["callback"] = callbackId,
            ["kind"] = kind,
            ["args"] = args
        };

        string reply = await dispatcher(message.ToJsonString()).ConfigureAwait(false);
        JsonObject envelope = JsonNode.Parse(string.IsNullOrWhiteSpace(reply) ? "{\"ok\":true}" : reply) as JsonObject
            ?? throw new InvalidOperationException("A callback returned an invalid reply.");

        if (InteropJson.Bool(envelope, "ok"))
        {
            return InteropJson.Detach(envelope, "result");
        }

        JsonNode? error = envelope["error"];
        throw new InteropCallbackException(
            InteropJson.Str(error, "message") ?? "A StemCode callback failed.",
            InteropJson.Str(error, "type"));
    }

    /// <summary>
    /// Synchronous form for .NET extension points that are not asynchronous. Runs
    /// on the thread pool so it never blocks the host language's own thread.
    /// </summary>
    public static JsonNode? Call(string callbackId, string kind, JsonObject args)
    {
        return Task.Run(() => CallAsync(callbackId, kind, args)).GetAwaiter().GetResult();
    }

    // --- Continuations ---------------------------------------------------

    /// <summary>Registers a step the host language can call back into (for example a middleware's next).</summary>
    public static string AddContinuation(Func<JsonObject, Task<JsonNode?>> continuation)
    {
        string token = "c" + Guid.NewGuid().ToString("N");
        Continuations[token] = continuation;
        return token;
    }

    public static void RemoveContinuation(string token)
    {
        Continuations.TryRemove(token, out _);
    }

    public static Task<JsonNode?> RunContinuationAsync(string token, JsonObject args)
    {
        return Continuations.TryGetValue(token, out Func<JsonObject, Task<JsonNode?>>? continuation)
            ? continuation(args)
            : throw new InvalidOperationException("This continuation is no longer active. Call next() only while the middleware runs.");
    }
}

/// <summary>
/// Delivers notifications to one host-language callback in the order they were
/// raised, without blocking the code that raised them.
/// </summary>
internal sealed class InteropEventSink(string callbackId)
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;

    public string CallbackId { get; } = callbackId;

    public void Emit(string kind, JsonObject args)
    {
        lock (_gate)
        {
            _tail = DeliverAsync(_tail, kind, args);
        }
    }

    /// <summary>Completes once every notification raised so far has been delivered.</summary>
    public Task FlushAsync()
    {
        lock (_gate)
        {
            return _tail;
        }
    }

    private async Task DeliverAsync(Task previous, string kind, JsonObject args)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await InteropRuntime.CallAsync(CallbackId, kind, args).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failing listener must not break the run that raised the event.
        }
    }

    public static Task FlushAsync(InteropEventSink? sink) => sink?.FlushAsync() ?? Task.CompletedTask;
}

/// <summary>Small JSON helpers over <see cref="JsonNode"/> (trimming and AOT safe).</summary>
internal static class InteropJson
{
    public static string? Str(JsonNode? node, string name)
    {
        JsonNode? value = node is JsonObject obj && obj.TryGetPropertyValue(name, out JsonNode? v) ? v : null;
        return value is JsonValue jsonValue
            ? jsonValue.GetValueKind() == JsonValueKind.String ? jsonValue.GetValue<string>() : jsonValue.ToJsonString()
            : value?.ToJsonString();
    }

    public static string RequiredStr(JsonNode? node, string name)
    {
        string? value = Str(node, name);
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"A non-empty '{name}' value is required.")
            : value;
    }

    public static bool Has(JsonNode? node, string name)
    {
        return node is JsonObject obj && obj.ContainsKey(name);
    }

    public static bool Bool(JsonNode? node, string name, bool fallback = false)
    {
        return OptionalBool(node, name) ?? fallback;
    }

    public static bool? OptionalBool(JsonNode? node, string name)
    {
        JsonNode? value = node is JsonObject obj && obj.TryGetPropertyValue(name, out JsonNode? v) ? v : null;
        return value is JsonValue jsonValue
            ? jsonValue.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(jsonValue.GetValue<string>(), out bool parsed) ? parsed : null,
                _ => null
            }
            : null;
    }

    public static int? Int(JsonNode? node, string name)
    {
        JsonNode? value = node is JsonObject obj && obj.TryGetPropertyValue(name, out JsonNode? v) ? v : null;
        return value is JsonValue jsonValue && jsonValue.GetValueKind() == JsonValueKind.Number
            ? (int)jsonValue.GetValue<double>()
            : null;
    }

    public static JsonObject? Obj(JsonNode? node, string name)
    {
        return node is JsonObject obj && obj.TryGetPropertyValue(name, out JsonNode? v) ? v as JsonObject : null;
    }

    public static JsonArray? Arr(JsonNode? node, string name)
    {
        return node is JsonObject obj && obj.TryGetPropertyValue(name, out JsonNode? v) ? v as JsonArray : null;
    }

    public static IReadOnlyList<string> Strings(JsonNode? node, string name)
    {
        return Arr(node, name)?
            .Select(static item => item is JsonValue value && value.GetValueKind() == JsonValueKind.String
                ? value.GetValue<string>()
                : item?.ToJsonString())
            .Where(static item => item is not null)
            .Select(static item => item!)
            .ToArray() ?? [];
    }

    /// <summary>Removes a property from its parent so the node can be reused elsewhere.</summary>
    public static JsonNode? Detach(JsonObject parent, string name)
    {
        if (!parent.TryGetPropertyValue(name, out JsonNode? value))
        {
            return null;
        }

        parent.Remove(name);
        return value;
    }

    public static JsonArray Array(IEnumerable<string> values)
    {
        return new JsonArray([.. values.Select(static value => (JsonNode?)JsonValue.Create(value))]);
    }

    public static JsonArray Array(IEnumerable<JsonNode?> values)
    {
        return new JsonArray([.. values]);
    }

    public static JsonObject StringMap(IEnumerable<KeyValuePair<string, string>> values)
    {
        JsonObject obj = [];
        foreach ((string key, string value) in values)
        {
            obj[key] = value;
        }

        return obj;
    }

    public static Dictionary<string, string> ReadStringMap(JsonNode? node)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                if (value is not null)
                {
                    map[key] = value is JsonValue v && v.GetValueKind() == JsonValueKind.String
                        ? v.GetValue<string>()
                        : value.ToJsonString();
                }
            }
        }

        return map;
    }

    /// <summary>Parses a JSON object or JSON text into a schema string.</summary>
    public static string? SchemaText(JsonNode? node, string name)
    {
        JsonNode? value = node is JsonObject obj && obj.TryGetPropertyValue(name, out JsonNode? v) ? v : null;
        return value switch
        {
            null => null,
            JsonValue text when text.GetValueKind() == JsonValueKind.String => text.GetValue<string>(),
            _ => value.ToJsonString()
        };
    }

    /// <summary>Converts a .NET value to JSON for the host language.</summary>
    public static JsonNode? ToNode(object? value)
    {
        return value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            string text => JsonValue.Create(text),
            bool boolean => JsonValue.Create(boolean),
            int number => JsonValue.Create(number),
            long number => JsonValue.Create(number),
            double number => JsonValue.Create(number),
            float number => JsonValue.Create(number),
            decimal number => JsonValue.Create(number),
            IEnumerable<string> strings => Array(strings),
            IReadOnlyList<JsonNode?> nodes => Array(nodes.Select(static item => item?.DeepClone())),
            _ => JsonValue.Create(value.ToString())
        };
    }

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    public static string EnumName<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        string name = value.ToString();
        return name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
    }

    public static TEnum ParseEnum<TEnum>(string? value, TEnum fallback)
        where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        string normalized = value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
        return Enum.TryParse(normalized, ignoreCase: true, out TEnum parsed)
            ? parsed
            : throw new ArgumentException($"'{value}' is not a valid {typeof(TEnum).Name} value.");
    }
}
