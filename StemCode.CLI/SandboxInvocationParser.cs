using StemCode.Infrastructure.WindowsSandbox;

namespace StemCode.CLI;

internal static class SandboxInvocationParser
{
    public static bool TryHandleSpecialInvocation(
        IReadOnlyList<string> args,
        out int exitCode)
    {
        if (TryHandleSetupInvocation(args, out exitCode))
        {
            return true;
        }

        return TryHandleRunnerInvocation(args, out exitCode);
    }

    private static bool TryHandleSetupInvocation(
        IReadOnlyList<string> args,
        out int exitCode)
    {
        exitCode = 0;

        int commandIndex = -1;
        for (int index = 0; index < args.Count; index++)
        {
            if (string.Equals(
                    args[index],
                    WindowsSandboxSetupOrchestrator.SetupCommandArgument,
                    StringComparison.Ordinal))
            {
                commandIndex = index;
                break;
            }
        }

        if (commandIndex < 0)
        {
            return false;
        }

        int payloadIndex = commandIndex + 1;
        if (payloadIndex >= args.Count || string.IsNullOrWhiteSpace(args[payloadIndex]))
        {
            Console.Error.WriteLine("Missing setup payload for Windows sandbox setup mode.");
            exitCode = ExitCodeMapper.UsageError;
            return true;
        }

        exitCode = WindowsSandboxSetupOrchestrator.RunEncodedSetupPayload(args[payloadIndex]);
        return true;
    }

    private static bool TryHandleRunnerInvocation(
        IReadOnlyList<string> args,
        out int exitCode)
    {
        return WindowsSandboxRunnerInvocation.TryHandle(args, out exitCode);
    }
}
