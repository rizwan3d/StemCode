namespace StemCode.Infrastructure.WindowsSandbox;

/// <summary>
/// Handles the private command-line invocation used when a StemCode host is
/// relaunched as the restricted Windows sandbox runner.
/// </summary>
public static class WindowsSandboxRunnerInvocation
{
    private const int UsageError = 2;

    public static bool TryHandle(
        IReadOnlyList<string> args,
        out int exitCode)
    {
        ArgumentNullException.ThrowIfNull(args);
        exitCode = 0;

        if (!args.Any(arg => string.Equals(
                arg,
                WindowsSandboxProcessRunner.RunnerCommandArgument,
                StringComparison.Ordinal)))
        {
            return false;
        }

        if (!TryReadPipeArgument(args, "--pipe-in", out string? pipeIn) ||
            !TryReadPipeArgument(args, "--pipe-out", out string? pipeOut))
        {
            Console.Error.WriteLine("Missing required pipe arguments for Windows sandbox runner mode.");
            exitCode = UsageError;
            return true;
        }

        exitCode = WindowsSandboxProcessRunner.RunPipeRunner(
            WindowsSandboxRunnerClient.ParsePipeArgument(pipeIn!),
            WindowsSandboxRunnerClient.ParsePipeArgument(pipeOut!));
        return true;
    }

    private static bool TryReadPipeArgument(
        IReadOnlyList<string> args,
        string optionName,
        out string? value)
    {
        value = null;

        for (int index = 0; index < args.Count; index++)
        {
            string arg = args[index];
            if (string.Equals(arg, optionName, StringComparison.OrdinalIgnoreCase))
            {
                int valueIndex = index + 1;
                if (valueIndex >= args.Count || string.IsNullOrWhiteSpace(args[valueIndex]))
                {
                    return false;
                }

                value = args[valueIndex].Trim();
                return true;
            }

            string prefix = optionName + "=";
            if (!arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string candidate = arg[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }

            value = candidate;
            return true;
        }

        return false;
    }
}
