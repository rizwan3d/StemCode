using StemCode.Application.Abstractions;
using StemCode.Application.Backend;
using StemCode.Application.Commands;
using StemCode.Application.Exceptions;
using StemCode.Application.Models;
using StemCode.Application.UI;

namespace StemCode.CLI;

internal static class SingleTurnRunner
{
    public static async Task<int> RunAsync(
        BackendRuntimeArguments runtimeArguments,
        string? providerAuthKey,
        string prompt,
        bool jsonOutput,
        bool autoApproveAllTools,
        bool streamJsonOutput = false,
        string? outputLastMessagePath = null)
    {
        // stream-json ends with the same result/error object --json prints, so the
        // final-output paths below treat it as JSON output.
        jsonOutput = jsonOutput || streamJsonOutput;

        if (string.IsNullOrWhiteSpace(prompt))
        {
            WriteError(jsonOutput, "missing_prompt", "No prompt was provided.");
            return ExitCodeMapper.UsageError;
        }

        TurnOutputOptions outputOptions = new(
            jsonOutput,
            runtimeArguments.Overrides.OutputSchema,
            outputLastMessagePath);

        ConsoleBridge consoleBridge = new(providerAuthKey);
        StreamJsonBridge? streamBridge = streamJsonOutput
            ? new StreamJsonBridge(consoleBridge, Console.Out)
            : null;
        IUiBridge uiBridge = streamBridge is null ? consoleBridge : streamBridge;
        await using IStemCodeBackend backend = new StemCodeBackend(
            runtimeArguments,
            sessionMcpServers: [],
            autoApproveAllTools);
        using CancellationTokenSource cancellation = new();
        ConsoleCancelEventHandler cancelKeyPressHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        Console.CancelKeyPress += cancelKeyPressHandler;

        try
        {
            BackendSessionInfo sessionInfo = await backend.InitializeAsync(uiBridge, cancellation.Token);
            streamBridge?.WriteInit(sessionInfo);

            string normalizedPrompt = prompt.Trim();
            if (normalizedPrompt.StartsWith("/", StringComparison.Ordinal) &&
                !McpPromptCommand.IsCandidate(normalizedPrompt))
            {
                return await RunSlashCommandAsync(
                    backend,
                    sessionInfo,
                    normalizedPrompt,
                    outputOptions,
                    uiBridge,
                    cancellation.Token);
            }

            ConversationTurnResult result = await backend.RunTurnAsync(
                normalizedPrompt,
                uiBridge,
                cancellation.Token);

            return await CompleteTurnAsync(
                backend,
                sessionInfo,
                result,
                outputOptions,
                uiBridge,
                cancellation.Token);
        }
        catch (PromptCancelledException exception)
        {
            WriteError(jsonOutput, "prompt_cancelled", exception.Message);
            return ExitCodeMapper.Error;
        }
        catch (OperationCanceledException)
        {
            WriteError(jsonOutput, "cancelled", "Cancelled.");
            return ExitCodeMapper.Cancelled;
        }
        catch (Exception exception)
        {
            WriteError(jsonOutput, "error", exception.Message);
            return ExitCodeMapper.Error;
        }
        finally
        {
            Console.CancelKeyPress -= cancelKeyPressHandler;
        }
    }

    private static async Task<int> RunSlashCommandAsync(
        IStemCodeBackend backend,
        BackendSessionInfo sessionInfo,
        string normalizedPrompt,
        TurnOutputOptions outputOptions,
        IUiBridge uiBridge,
        CancellationToken cancellationToken)
    {
        if (CustomSlashCommandService.TryExpand(
                Directory.GetCurrentDirectory(),
                normalizedPrompt,
                out CustomSlashCommandResolution? customCommand,
                out string? customCommandError))
        {
            if (customCommand is null)
            {
                WriteError(
                    outputOptions.JsonOutput,
                    "custom_command_error",
                    customCommandError ?? "Custom command could not be expanded.");
                return ExitCodeMapper.Error;
            }

            ConversationTurnResult customResult = await backend.RunTurnAsync(
                customCommand.ExpandedPrompt,
                uiBridge,
                cancellationToken);

            return await CompleteTurnAsync(
                backend,
                sessionInfo,
                customResult,
                outputOptions,
                uiBridge,
                cancellationToken);
        }

        if (outputOptions.OutputSchema is not null)
        {
            // Built-in commands do not produce a model answer, so the schema can't be
            // honored; failing is safer for CI than printing unvalidated output.
            string commandName = normalizedPrompt.Split(' ', 2)[0];
            WriteError(
                outputOptions.JsonOutput,
                "schema_not_applicable",
                $"--output-schema applies to agent turns; '{commandName}' is a built-in command.");
            return ExitCodeMapper.UsageError;
        }

        BackendCommandResult commandResult = await backend.RunCommandAsync(
            normalizedPrompt,
            cancellationToken);

        WriteLastMessage(
            outputOptions.OutputLastMessagePath,
            commandResult.CommandResult.Message?.Trim() ?? string.Empty);

        if (outputOptions.JsonOutput)
        {
            Console.WriteLine(CliJsonOutputWriter.FormatCommand(commandResult));
        }
        else
        {
            WriteCommandResult(commandResult.CommandResult);
        }

        return commandResult.CommandResult.FeedbackKind == ReplFeedbackKind.Error
            ? ExitCodeMapper.Error
            : ExitCodeMapper.Success;
    }

    private static async Task<int> CompleteTurnAsync(
        IStemCodeBackend backend,
        BackendSessionInfo sessionInfo,
        ConversationTurnResult result,
        TurnOutputOptions outputOptions,
        IUiBridge uiBridge,
        CancellationToken cancellationToken)
    {
        StructuredOutputSchema? outputSchema = outputOptions.OutputSchema;
        if (outputSchema is null)
        {
            WriteLastMessage(outputOptions.OutputLastMessagePath, result.ResponseText);
            Console.WriteLine(outputOptions.JsonOutput
                ? CliJsonOutputWriter.FormatTurn(result, sessionInfo)
                : result.ResponseText);
            return ExitCodeMapper.Success;
        }

        StructuredOutputValidationResult validation = outputSchema.Validate(result.ResponseText);
        if (!validation.IsValid)
        {
            // One corrective turn with the concrete validation errors.
            result = await backend.RunTurnAsync(
                outputSchema.CreateCorrectionPrompt(validation.Errors),
                uiBridge,
                cancellationToken);
            validation = outputSchema.Validate(result.ResponseText);
        }

        if (!validation.IsValid)
        {
            WriteLastMessage(outputOptions.OutputLastMessagePath, result.ResponseText);
            WriteSchemaValidationError(outputOptions.JsonOutput, validation.Errors, result.ResponseText);
            return ExitCodeMapper.SchemaValidationFailed;
        }

        string structuredOutput = validation.NormalizedJson!;
        WriteLastMessage(outputOptions.OutputLastMessagePath, structuredOutput);
        Console.WriteLine(outputOptions.JsonOutput
            ? CliJsonOutputWriter.FormatTurn(result, sessionInfo, structuredOutput)
            : structuredOutput);
        return ExitCodeMapper.Success;
    }

    private static void WriteLastMessage(string? path, string message)
    {
        if (path is null)
        {
            return;
        }

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, message);
    }

    private static void WriteSchemaValidationError(
        bool jsonOutput,
        IReadOnlyList<string> errors,
        string responseText)
    {
        if (jsonOutput)
        {
            Console.WriteLine(CliJsonOutputWriter.FormatSchemaValidationError(errors, responseText));
            return;
        }

        Console.Error.WriteLine("StemCode error: the final response did not match --output-schema:");
        foreach (string error in errors)
        {
            Console.Error.WriteLine($"  - {error}");
        }
    }

    private static void WriteError(
        bool jsonOutput,
        string errorCode,
        string message)
    {
        if (jsonOutput)
        {
            Console.WriteLine(CliJsonOutputWriter.FormatError(errorCode, message));
            return;
        }

        Console.Error.WriteLine(errorCode == "error"
            ? $"StemCode error: {message}"
            : message);
    }

    private static void WriteCommandResult(ReplCommandResult result)
    {
        if (string.IsNullOrWhiteSpace(result.Message))
        {
            return;
        }

        TextWriter writer = result.FeedbackKind == ReplFeedbackKind.Info
            ? Console.Out
            : Console.Error;

        string prefix = result.FeedbackKind switch
        {
            ReplFeedbackKind.Error => "Error: ",
            ReplFeedbackKind.Warning => "Warning: ",
            _ => string.Empty
        };

        writer.WriteLine(prefix + result.Message.Trim());
    }

    private sealed record TurnOutputOptions(
        bool JsonOutput,
        StructuredOutputSchema? OutputSchema,
        string? OutputLastMessagePath);
}
