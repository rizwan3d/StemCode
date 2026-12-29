using StemCode.Sdk.Interop;

namespace StemCode.Sdk.Js;

/// <summary>
/// Edge.js entry point used by the JavaScript/TypeScript SDK. It forwards each
/// call to <see cref="StemInteropHost"/>. The input is
/// <c>{ json: string, dispatcher?: function }</c>; the dispatcher, when given,
/// becomes the callback channel for tools, middleware, workflow steps and the
/// other code that runs in JavaScript.
/// </summary>
public sealed class StemCodeEdgeBridge
{
    public async Task<object?> Invoke(object input)
    {
        IDictionary<string, object?> request = ToDictionary(input);

        if (request.TryGetValue("dispatcher", out object? value) && value is Func<object, Task<object>> dispatcher)
        {
            StemInteropHost.SetDispatcher(message => OffNodeThread(dispatcher(message)));
        }

        string json = request.TryGetValue("json", out object? text) && text is not null
            ? text.ToString() ?? string.Empty
            : throw new ArgumentException("A 'json' request is required.");
        return await StemInteropHost.InvokeAsync(json).ConfigureAwait(false);
    }

    /// <summary>
    /// Edge.js completes JavaScript calls on the Node.js thread, and .NET code
    /// awaiting them would continue there. If that code then waited for another
    /// JavaScript call (a synchronous callback such as a workflow edge
    /// condition), Node.js could never run it. The reply is therefore handed to
    /// a thread-pool thread before any .NET code continues.
    /// </summary>
    private static Task<string> OffNodeThread(Task<object> pending)
    {
        TaskCompletionSource<string> reply = new();
        pending.ContinueWith(
            static (completed, state) => ThreadPool.UnsafeQueueUserWorkItem(
                static item =>
                {
                    (Task<object> task, TaskCompletionSource<string> target) = item;
                    if (task.IsCanceled)
                    {
                        target.TrySetCanceled();
                    }
                    else if (task.Exception is { } exception)
                    {
                        target.TrySetException(exception.InnerExceptions);
                    }
                    else
                    {
                        target.TrySetResult(task.Result?.ToString() ?? string.Empty);
                    }
                },
                (completed, (TaskCompletionSource<string>)state!),
                preferLocal: false),
            reply,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return reply.Task;
    }

    private static IDictionary<string, object?> ToDictionary(object value)
    {
        if (value is IDictionary<string, object> dictionary)
        {
            return dictionary.ToDictionary(static pair => pair.Key, static pair => (object?)pair.Value);
        }

        throw new ArgumentException("Expected a JavaScript object payload.", nameof(value));
    }
}
