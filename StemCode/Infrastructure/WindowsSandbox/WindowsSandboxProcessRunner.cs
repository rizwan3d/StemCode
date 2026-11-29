using Microsoft.Win32.SafeHandles;
using StemCode.Application.Models;
using StemCode.Infrastructure.Secrets;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace StemCode.Infrastructure.WindowsSandbox;

internal static class WindowsSandboxProcessRunner
{
    public const string RunnerCommandArgument = "--stemcode-windows-sandbox-runner";
    private const uint HandleFlagInherit = 0x00000001;
    private const int BufferSize = 4096;
    private const int CreateProcessWithLogonWCommandLineLimit = 1024;
    private static readonly TimeSpan RunnerTerminateGracePeriod = TimeSpan.FromSeconds(3);
    internal const int StatusDllInitFailed = unchecked((int)0xC0000142);

    public static async Task<ProcessExecutionResult> RunAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows sandbox process launch is only available on Windows.");
        }

        WindowsSandboxPaths.EnsureStateDirectories(context.StemCodeHome);
        WindowsSandboxLog.Write(context.StemCodeHome, $"command start: mode={context.Mode}, cwd={context.CommandCwd}, file={request.FileName}, private_desktop={context.UsePrivateDesktop}");
        ProcessExecutionResult result = await RunWithPreparedAclsAsync(
            request,
            context,
            cancellationToken,
            static (innerRequest, innerContext, innerCancellationToken) => LaunchViaSelfRunnerAsync(
                innerRequest,
                innerContext,
                innerCancellationToken));
        WindowsSandboxLog.Write(context.StemCodeHome, $"command exit: code={result.ExitCode}");
        return result;
    }

    public static async Task<IBackgroundProcessHandle> StartBackgroundAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows sandbox process launch is only available on Windows.");
        }

        WindowsSandboxPaths.EnsureStateDirectories(context.StemCodeHome);
        WindowsSandboxLog.Write(context.StemCodeHome, $"background command start: mode={context.Mode}, cwd={context.CommandCwd}, file={request.FileName}");

        IReadOnlyDictionary<string, string> sandboxEnvironment = BuildSandboxEnvironmentMap(
            request.EnvironmentVariables,
            context.StemCodeHome);
        WindowsAllowDenyPaths paths = WindowsAllowDenyPlanner.Compute(
            context.Mode,
            context.PolicyCwd,
            context.CommandCwd,
            context.WritableRoots,
            sandboxEnvironment,
            context.IncludeTempEnvironmentVariables,
            context.ResolvedRestrictedPathPolicy);
        EnsureSetupFresh(context, paths);

        WindowsCapabilitySids capabilitySids = WindowsCapabilitySidStore.LoadOrCreate(context.StemCodeHome);
        string workspaceSid = WindowsCapabilitySidStore.WorkspaceSidForCwd(context.StemCodeHome, context.CommandCwd);

        // Unlike the foreground path, the prepared ACEs must remain applied for the full lifetime of
        // the background command. Ownership of the revocation list transfers to the returned handle,
        // which revokes them when it is disposed (i.e. when the terminal is stopped/expires).
        List<(string Path, string Sid, FileSystemRights Rights, AccessControlType Type)> temporaryAces = [];
        bool transferred = false;
        try
        {
            string sandboxGroupSid = SandboxGroupSids()[0];
            PrepareAcls(context, capabilitySids, workspaceSid, sandboxGroupSid, paths, temporaryAces, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            request = MaterializeExternalExecutableIfNeeded(request, context);
            WindowsSandboxBackgroundProcess handle = await LaunchBackgroundViaSelfRunnerAsync(
                request,
                context,
                temporaryAces,
                cancellationToken);
            transferred = true;
            WindowsSandboxLog.Write(context.StemCodeHome, "background command launched");
            return handle;
        }
        catch (Exception exception)
        {
            WindowsSandboxLog.Write(context.StemCodeHome, $"background command failure: {exception.GetType().Name}: {exception.Message}");
            throw;
        }
        finally
        {
            if (!transferred)
            {
                foreach ((string path, string sid, FileSystemRights rights, AccessControlType type) in temporaryAces)
                {
                    try
                    {
                        WindowsSandboxAcl.RevokeAce(path, sid, rights, type);
                    }
                    catch (Exception exception)
                    {
                        WindowsSandboxLog.Write(context.StemCodeHome, $"cleanup failure: revoke ACE {path}: {exception.Message}");
                    }
                }
            }
        }
    }

    internal static Task<ProcessExecutionResult> RunPreparedRestrictedChildAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        CancellationToken cancellationToken)
    {
        return RunWithPreparedAclsAsync(
            request,
            context,
            cancellationToken,
            static (innerRequest, innerContext, innerCancellationToken) => RunRestrictedChildAsync(
                innerRequest,
                innerContext,
                innerCancellationToken));
    }

    private static async Task<ProcessExecutionResult> RunWithPreparedAclsAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        CancellationToken cancellationToken,
        Func<ProcessExecutionRequest, WindowsSandboxExecutionContext, CancellationToken, Task<ProcessExecutionResult>> launcher)
    {
        IReadOnlyDictionary<string, string> sandboxEnvironment = BuildSandboxEnvironmentMap(
            request.EnvironmentVariables,
            context.StemCodeHome);
        WindowsAllowDenyPaths paths = WindowsAllowDenyPlanner.Compute(
            context.Mode,
            context.PolicyCwd,
            context.CommandCwd,
            context.WritableRoots,
            sandboxEnvironment,
            context.IncludeTempEnvironmentVariables,
            context.ResolvedRestrictedPathPolicy);
        EnsureSetupFresh(context, paths);

        WindowsCapabilitySids capabilitySids = WindowsCapabilitySidStore.LoadOrCreate(context.StemCodeHome);
        string workspaceSid = WindowsCapabilitySidStore.WorkspaceSidForCwd(context.StemCodeHome, context.CommandCwd);

        List<(string Path, string Sid, FileSystemRights Rights, AccessControlType Type)> temporaryAces = [];
        try
        {
            string sandboxGroupSid = SandboxGroupSids()[0];
            long aclStart = Stopwatch.GetTimestamp();
            PrepareAcls(context, capabilitySids, workspaceSid, sandboxGroupSid, paths, temporaryAces, cancellationToken);
            WindowsSandboxLog.Write(context.StemCodeHome, $"acls prepared: elapsed_ms={(long)Stopwatch.GetElapsedTime(aclStart).TotalMilliseconds}, temporary_aces={temporaryAces.Count}");
            cancellationToken.ThrowIfCancellationRequested();
            request = MaterializeExternalExecutableIfNeeded(request, context);
            ProcessExecutionResult result = await ExecuteWithStartupRetryAsync(
                async innerCancellationToken => await launcher(
                    request,
                    context,
                    innerCancellationToken),
                context.StemCodeHome,
                cancellationToken);
            return result;
        }
        catch (Exception exception)
        {
            WindowsSandboxLog.Write(context.StemCodeHome, $"command failure: {exception.GetType().Name}: {exception.Message}");
            throw;
        }
        finally
        {
            foreach ((string path, string sid, FileSystemRights rights, AccessControlType type) in temporaryAces)
            {
                try
                {
                    WindowsSandboxAcl.RevokeAce(path, sid, rights, type);
                }
                catch (Exception exception)
                {
                    WindowsSandboxLog.Write(context.StemCodeHome, $"cleanup failure: revoke ACE {path}: {exception.Message}");
                }
            }
        }
    }

    public static int RunPipeRunner(string pipeIn, string pipeOut)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows sandbox runner is only available on Windows.");
        }

        try
        {
            RunPipeRunnerAsync(pipeIn, pipeOut, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Windows sandbox runner failed: {exception.Message}");
            return 126;
        }
    }

    private static async Task<ProcessExecutionResult> RunRestrictedChildAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        CancellationToken cancellationToken)
    {
        WindowsCapabilitySids capabilitySids = WindowsCapabilitySidStore.LoadOrCreate(context.StemCodeHome);
        string workspaceSid = WindowsCapabilitySidStore.WorkspaceSidForCwd(context.StemCodeHome, context.CommandCwd);
        string[] restrictingSids = context.Mode == ToolSandboxMode.ReadOnly
            ? [capabilitySids.Readonly]
            : [capabilitySids.Workspace, workspaceSid];
        bool includeCurrentUserSid = string.Equals(Environment.UserName, WindowsSandboxPaths.OfflineUsername, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(Environment.UserName, WindowsSandboxPaths.OnlineUsername, StringComparison.OrdinalIgnoreCase);

        using WindowsSandboxToken token = includeCurrentUserSid
            ? WindowsSandboxToken.CreateRestrictedForCurrentUser(restrictingSids)
            : WindowsSandboxToken.CreateRestricted(restrictingSids);
        return await LaunchWithCreateProcessAsUserAsync(request, token, context, cancellationToken);
    }

    private static async Task<ProcessExecutionResult> LaunchViaSelfRunnerAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        CancellationToken cancellationToken)
    {
        WindowsSandboxRunnerPayload payload = BuildRunnerPayload(request, context, background: false);

        string payloadB64 = EncodeRunnerPayload(payload);
        WindowsSandboxLaunchCommand launchCommand = CreateSelfLaunchCommand(context.StemCodeHome);
        (string pipeIn, string pipeOut) = WindowsSandboxRunnerClient.CreatePipeNames();
        string parameters = CreateRunnerBootstrapParameters(
            launchCommand.ParametersPrefix,
            pipeIn,
            pipeOut);
        string commandLineText = QuoteWindowsArgument(launchCommand.FileName) + " " + parameters;
        const string domain = ".";
        const uint creationFlags = WindowsSandboxNative.CreateUnicodeEnvironment | WindowsSandboxNative.CreateNoWindow;
        const bool environmentBlockIsNull = true;

        WindowsSandboxNative.ProcessInformation processInformation = default;
        string sandboxUserSid = string.Empty;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            WindowsSandboxCredentials credentials;
            try
            {
                credentials = WindowsSandboxIdentity.LoadOfflineCredentials(context.StemCodeHome);
            }
            catch (Exception exception)
            {
                WindowsSandboxRunnerStartupContext credentialFailureContext = new(
                    context.StemCodeHome,
                    Path.GetFullPath(launchCommand.FileName),
                    commandLineText,
                    context.CommandCwd,
                    WindowsSandboxPaths.OfflineUsername,
                    domain,
                    creationFlags,
                    LogonWithProfile: true,
                    environmentBlockIsNull);
                WindowsSandboxRunnerStartupDiagnostics credentialDiagnostics =
                    WindowsSandboxRunnerStartupDiagnostics.FromWin32Error(1326, credentialFailureContext);
                credentialDiagnostics.Log(context.StemCodeHome);
                WindowsSandboxLog.Write(context.StemCodeHome, $"runner credential load failure: {exception.GetType().Name}: {exception.Message}");
                if (attempt == 0 && TryRecoverRunnerStartup(context, 1326))
                {
                    WindowsSandboxLog.Write(context.StemCodeHome, "runner credential recovery attempted");
                    continue;
                }

                throw new Win32Exception(1326, credentialDiagnostics.Text + Environment.NewLine + "credential_load_error=" + exception.Message);
            }

            WindowsSandboxRunnerStartupContext startupContext = new(
                context.StemCodeHome,
                Path.GetFullPath(launchCommand.FileName),
                commandLineText,
                context.CommandCwd,
                credentials.Username,
                domain,
                creationFlags,
                LogonWithProfile: true,
                environmentBlockIsNull);
            sandboxUserSid = ResolveAccountSid(credentials.Username, domain).Value;

            try
            {
                EnsureRunnerStartupPreflight(context, startupContext);
            }
            catch (Win32Exception exception) when (attempt == 0 && TryRecoverRunnerStartup(context, exception.NativeErrorCode))
            {
                WindowsSandboxLog.Write(context.StemCodeHome, $"runner startup preflight recovery attempted: error={exception.NativeErrorCode}");
                continue;
            }
            StringBuilder commandLine = new(commandLineText);
            WindowsSandboxNative.StartupInfo startupInfo = new()
            {
                cb = Marshal.SizeOf<WindowsSandboxNative.StartupInfo>()
            };

            bool created = WindowsSandboxNative.CreateProcessWithLogonW(
                credentials.Username,
                domain,
                credentials.Password,
                WindowsSandboxNative.LogonWithProfile,
                launchCommand.FileName,
                commandLine,
                creationFlags,
                IntPtr.Zero,
                context.CommandCwd,
                ref startupInfo,
                out processInformation);
            if (created)
            {
                break;
            }

            int error = Marshal.GetLastWin32Error();
            WindowsSandboxRunnerStartupDiagnostics diagnostics =
                WindowsSandboxRunnerStartupDiagnostics.FromWin32Error(
                    error,
                    startupContext,
                    commandLineTooLong: IsCommandLineTooLongForCreateProcessWithLogonW(error, commandLineText));
            diagnostics.Log(context.StemCodeHome);
            if (attempt == 0 && TryRecoverRunnerStartup(context, error))
            {
                WindowsSandboxLog.Write(context.StemCodeHome, $"runner startup recovery attempted: error={error}");
                continue;
            }

            throw new Win32Exception(error, diagnostics.Text);
        }

        WindowsSandboxJobObject? jobObject = null;
        NamedPipeServerStream? inboundServer = null;
        NamedPipeServerStream? outboundServer = null;
        try
        {
            jobObject = CreateRunnerJobObject(processInformation, context.StemCodeHome);
            inboundServer = WindowsSandboxRunnerClient.CreateInboundServer(pipeIn, sandboxUserSid);
            outboundServer = WindowsSandboxRunnerClient.CreateOutboundServer(pipeOut, sandboxUserSid);
            WindowsSandboxLog.Write(context.StemCodeHome, $"runner launched: pid={processInformation.dwProcessId}, file={launchCommand.FileName}");

            await Task.WhenAll(
                inboundServer.WaitForConnectionAsync(cancellationToken),
                outboundServer.WaitForConnectionAsync(cancellationToken));

            await WindowsSandboxFramedIpc.WriteAsync(
                inboundServer,
                new WindowsSandboxIpcMessage
                {
                    Kind = WindowsSandboxIpcMessageKind.SpawnRequest,
                    PayloadBase64 = payloadB64
                },
                cancellationToken);

            WindowsSandboxIpcMessage ready = await WindowsSandboxFramedIpc.ReadAsync(outboundServer, cancellationToken);
            if (ready.Kind != WindowsSandboxIpcMessageKind.SpawnReady)
            {
                throw new InvalidOperationException("Windows sandbox runner did not acknowledge the spawn request.");
            }

            while (true)
            {
                WindowsSandboxIpcMessage message = await WindowsSandboxFramedIpc.ReadAsync(outboundServer, cancellationToken);
                switch (message.Kind)
                {
                    case WindowsSandboxIpcMessageKind.Exit:
                        if (string.IsNullOrWhiteSpace(message.PayloadBase64))
                        {
                            throw new InvalidOperationException("Windows sandbox runner exit message was missing the result payload.");
                        }

                        WindowsSandboxRunnerResult result = DecodeRunnerResult(message.PayloadBase64);
                        return new ProcessExecutionResult(result.ExitCode, result.Stdout, result.Stderr);

                    case WindowsSandboxIpcMessageKind.Error:
                        throw new InvalidOperationException(message.Error ?? "Windows sandbox runner reported an unknown startup failure.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (processInformation.hProcess != IntPtr.Zero &&
                WindowsSandboxNative.GetExitCodeProcess(processInformation.hProcess, out uint exitCode))
            {
                WindowsSandboxLog.Write(context.StemCodeHome, $"runner connect canceled: pid={processInformation.dwProcessId}, exit_code={unchecked((int)exitCode)}");
            }

            if (inboundServer is not null)
            {
                await TryRequestRunnerTerminationAsync(
                    inboundServer,
                    processInformation,
                    context.StemCodeHome);
            }
            else if (processInformation.hProcess != IntPtr.Zero)
            {
                TryWaitForProcessExit(
                    processInformation.hProcess,
                    RunnerTerminateGracePeriod,
                    context.StemCodeHome);
            }

            throw;
        }
        finally
        {
            inboundServer?.Dispose();
            outboundServer?.Dispose();

            if (processInformation.hThread != IntPtr.Zero)
            {
                WindowsSandboxNative.CloseHandle(processInformation.hThread);
            }

            if (processInformation.hProcess != IntPtr.Zero)
            {
                WindowsSandboxNative.CloseHandle(processInformation.hProcess);
            }

            jobObject?.Dispose();
        }
    }

    private static async Task<WindowsSandboxBackgroundProcess> LaunchBackgroundViaSelfRunnerAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        IReadOnlyList<(string Path, string Sid, FileSystemRights Rights, AccessControlType Type)> temporaryAces,
        CancellationToken cancellationToken)
    {
        WindowsSandboxRunnerPayload payload = BuildRunnerPayload(request, context, background: true);
        string payloadB64 = EncodeRunnerPayload(payload);
        WindowsSandboxLaunchCommand launchCommand = CreateSelfLaunchCommand(context.StemCodeHome);
        (string pipeIn, string pipeOut) = WindowsSandboxRunnerClient.CreatePipeNames();
        string parameters = CreateRunnerBootstrapParameters(
            launchCommand.ParametersPrefix,
            pipeIn,
            pipeOut);
        string commandLineText = QuoteWindowsArgument(launchCommand.FileName) + " " + parameters;
        const string domain = ".";
        const uint creationFlags = WindowsSandboxNative.CreateUnicodeEnvironment | WindowsSandboxNative.CreateNoWindow;
        const bool environmentBlockIsNull = true;

        WindowsSandboxNative.ProcessInformation processInformation = default;
        string sandboxUserSid = string.Empty;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            WindowsSandboxCredentials credentials;
            try
            {
                credentials = WindowsSandboxIdentity.LoadOfflineCredentials(context.StemCodeHome);
            }
            catch (Exception exception)
            {
                WindowsSandboxLog.Write(context.StemCodeHome, $"background runner credential load failure: {exception.GetType().Name}: {exception.Message}");
                if (attempt == 0 && TryRecoverRunnerStartup(context, 1326))
                {
                    continue;
                }

                throw new Win32Exception(1326, "credential_load_error=" + exception.Message);
            }

            WindowsSandboxRunnerStartupContext startupContext = new(
                context.StemCodeHome,
                Path.GetFullPath(launchCommand.FileName),
                commandLineText,
                context.CommandCwd,
                credentials.Username,
                domain,
                creationFlags,
                LogonWithProfile: true,
                environmentBlockIsNull);
            sandboxUserSid = ResolveAccountSid(credentials.Username, domain).Value;

            try
            {
                EnsureRunnerStartupPreflight(context, startupContext);
            }
            catch (Win32Exception exception) when (attempt == 0 && TryRecoverRunnerStartup(context, exception.NativeErrorCode))
            {
                WindowsSandboxLog.Write(context.StemCodeHome, $"background runner startup preflight recovery attempted: error={exception.NativeErrorCode}");
                continue;
            }

            StringBuilder commandLine = new(commandLineText);
            WindowsSandboxNative.StartupInfo startupInfo = new()
            {
                cb = Marshal.SizeOf<WindowsSandboxNative.StartupInfo>()
            };

            bool created = WindowsSandboxNative.CreateProcessWithLogonW(
                credentials.Username,
                domain,
                credentials.Password,
                WindowsSandboxNative.LogonWithProfile,
                launchCommand.FileName,
                commandLine,
                creationFlags,
                IntPtr.Zero,
                context.CommandCwd,
                ref startupInfo,
                out processInformation);
            if (created)
            {
                break;
            }

            int error = Marshal.GetLastWin32Error();
            WindowsSandboxRunnerStartupDiagnostics diagnostics =
                WindowsSandboxRunnerStartupDiagnostics.FromWin32Error(
                    error,
                    startupContext,
                    commandLineTooLong: IsCommandLineTooLongForCreateProcessWithLogonW(error, commandLineText));
            diagnostics.Log(context.StemCodeHome);
            if (attempt == 0 && TryRecoverRunnerStartup(context, error))
            {
                WindowsSandboxLog.Write(context.StemCodeHome, $"background runner startup recovery attempted: error={error}");
                continue;
            }

            throw new Win32Exception(error, diagnostics.Text);
        }

        NamedPipeServerStream? inboundServer = null;
        NamedPipeServerStream? outboundServer = null;
        WindowsSandboxJobObject? jobObject = null;
        bool ownershipTransferred = false;
        try
        {
            jobObject = CreateRunnerJobObject(processInformation, context.StemCodeHome);
            inboundServer = WindowsSandboxRunnerClient.CreateInboundServer(pipeIn, sandboxUserSid);
            outboundServer = WindowsSandboxRunnerClient.CreateOutboundServer(pipeOut, sandboxUserSid);
            WindowsSandboxLog.Write(context.StemCodeHome, $"background runner launched: pid={processInformation.dwProcessId}, file={launchCommand.FileName}");

            await Task.WhenAll(
                inboundServer.WaitForConnectionAsync(cancellationToken),
                outboundServer.WaitForConnectionAsync(cancellationToken));

            await WindowsSandboxFramedIpc.WriteAsync(
                inboundServer,
                new WindowsSandboxIpcMessage
                {
                    Kind = WindowsSandboxIpcMessageKind.SpawnRequest,
                    PayloadBase64 = payloadB64
                },
                cancellationToken);

            WindowsSandboxIpcMessage ready = await WindowsSandboxFramedIpc.ReadAsync(outboundServer, cancellationToken);
            if (ready.Kind != WindowsSandboxIpcMessageKind.SpawnReady)
            {
                throw new InvalidOperationException("Windows sandbox runner did not acknowledge the background spawn request.");
            }

            WindowsSandboxBackgroundProcess handle = new(
                processInformation,
                jobObject,
                inboundServer,
                outboundServer,
                context.StemCodeHome,
                temporaryAces);
            ownershipTransferred = true;
            return handle;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                inboundServer?.Dispose();
                outboundServer?.Dispose();
                jobObject?.Dispose();
                if (processInformation.hProcess != IntPtr.Zero)
                {
                    WindowsSandboxNative.TerminateProcess(processInformation.hProcess, 1);
                }

                if (processInformation.hThread != IntPtr.Zero)
                {
                    WindowsSandboxNative.CloseHandle(processInformation.hThread);
                }

                if (processInformation.hProcess != IntPtr.Zero)
                {
                    WindowsSandboxNative.CloseHandle(processInformation.hProcess);
                }
            }
        }
    }

    private static WindowsSandboxJobObject CreateRunnerJobObject(
        WindowsSandboxNative.ProcessInformation processInformation,
        string stemCodeHome)
    {
        if (processInformation.hProcess == IntPtr.Zero)
        {
            throw new InvalidOperationException("Windows sandbox runner launch did not provide a process handle.");
        }

        WindowsSandboxJobObject jobObject = WindowsSandboxJobObject.CreateKillOnClose();
        try
        {
            jobObject.AssignProcess(processInformation.hProcess);
            WindowsSandboxLog.Write(stemCodeHome, $"runner job attached: pid={processInformation.dwProcessId}");
            return jobObject;
        }
        catch (Exception exception)
        {
            WindowsSandboxLog.Write(stemCodeHome, $"runner job attach failed: {exception.GetType().Name}: {exception.Message}");
            jobObject.Dispose();
            try
            {
                WindowsSandboxNative.TerminateProcess(processInformation.hProcess, 1);
            }
            catch
            {
            }

            throw;
        }
    }

    private static async Task TryRequestRunnerTerminationAsync(
        Stream inboundServer,
        WindowsSandboxNative.ProcessInformation processInformation,
        string stemCodeHome)
    {
        try
        {
            await WindowsSandboxFramedIpc.WriteAsync(
                inboundServer,
                new WindowsSandboxIpcMessage
                {
                    Kind = WindowsSandboxIpcMessageKind.Terminate
                },
                CancellationToken.None);
            WindowsSandboxLog.Write(stemCodeHome, $"runner terminate requested: pid={processInformation.dwProcessId}");
        }
        catch (Exception exception) when (
            exception is IOException or ObjectDisposedException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            WindowsSandboxLog.Write(stemCodeHome, $"runner terminate request failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        if (processInformation.hProcess != IntPtr.Zero &&
            !TryWaitForProcessExit(processInformation.hProcess, RunnerTerminateGracePeriod, stemCodeHome))
        {
            WindowsSandboxLog.Write(stemCodeHome, $"runner terminate grace expired: pid={processInformation.dwProcessId}");
        }
    }

    private static bool TryWaitForProcessExit(
        IntPtr processHandle,
        TimeSpan timeout,
        string stemCodeHome)
    {
        uint waitResult = WindowsSandboxNative.WaitForSingleObject(
            processHandle,
            (uint)Math.Clamp(timeout.TotalMilliseconds, 0, uint.MaxValue));

        return waitResult switch
        {
            WindowsSandboxNative.WaitObject0 => true,
            WindowsSandboxNative.WaitTimeout => false,
            WindowsSandboxNative.WaitFailed => LogWaitFailure(stemCodeHome),
            _ => false
        };
    }

    private static bool LogWaitFailure(string stemCodeHome)
    {
        WindowsSandboxLog.Write(
            stemCodeHome,
            $"runner wait failed: win32={Marshal.GetLastWin32Error()}");
        return false;
    }

    private static void EnsureSetupFresh(
        WindowsSandboxExecutionContext context,
        WindowsAllowDenyPaths paths)
    {
        WindowsSandboxSetupOrchestrator.EnsureSetupFresh(
            new WindowsSandboxSetupPayload
            {
                StemCodeHome = context.StemCodeHome,
                CommandCwd = context.CommandCwd,
                ReadRoots = [context.CommandCwd, .. WindowsSandboxSetupRoots.PlatformDefaultReadRoots],
                WriteRoots = [.. paths.Allow],
                DenyWritePaths = [.. paths.Deny],
                DenyReadPaths = [.. paths.DenyRead],
                RealUser = Environment.UserName,
                SandboxUsernames =
                [
                    WindowsSandboxPaths.OfflineUsername,
                    WindowsSandboxPaths.OnlineUsername
                ]
            },
            needsElevation: !WindowsSandboxSetupOrchestrator.IsElevated());
    }

    private static void EnsureRunnerStartupPreflight(
        WindowsSandboxExecutionContext context,
        WindowsSandboxRunnerStartupContext startupContext)
    {
        if (!File.Exists(WindowsSandboxPaths.SetupMarkerPath(context.StemCodeHome)) ||
            !File.Exists(WindowsSandboxPaths.SandboxUsersPath(context.StemCodeHome)))
        {
            ThrowRunnerStartupPreflightFailure(2, startupContext);
        }

        if (!Path.IsPathFullyQualified(startupContext.RunnerExecutablePath) ||
            !File.Exists(startupContext.RunnerExecutablePath))
        {
            ThrowRunnerStartupPreflightFailure(2, startupContext);
        }

        if (string.IsNullOrWhiteSpace(startupContext.Cwd) || !Directory.Exists(startupContext.Cwd))
        {
            ThrowRunnerStartupPreflightFailure(267, startupContext);
        }

        EnsureLocalAccountResolvable(startupContext.Username, startupContext.Domain, startupContext);
        EnsureLocalAccountResolvable(WindowsSandboxPaths.SandboxGroupName, startupContext.Domain, startupContext);
        EnsureSandboxUserGroupMembership(startupContext.Username, startupContext);
        EnsureSandboxBinUsable(context.StemCodeHome, startupContext);
        EnsureSandboxPipeSecurityDescriptorBuilds(startupContext.Username, startupContext.Domain, startupContext);
    }

    private static void ThrowRunnerStartupPreflightFailure(
        int error,
        WindowsSandboxRunnerStartupContext startupContext)
    {
        WindowsSandboxRunnerStartupDiagnostics diagnostics =
            WindowsSandboxRunnerStartupDiagnostics.FromWin32Error(
                error,
                startupContext,
                commandLineTooLong: IsCommandLineTooLongForCreateProcessWithLogonW(error, startupContext.CommandLine));
        diagnostics.Log(startupContext.StemCodeHome);
        throw new Win32Exception(error, diagnostics.Text);
    }

    private static void EnsureLocalAccountResolvable(
        string accountName,
        string domain,
        WindowsSandboxRunnerStartupContext startupContext)
    {
        try
        {
            _ = ResolveAccountSid(accountName, domain);
        }
        catch
        {
            ThrowRunnerStartupPreflightFailure(1326, startupContext);
        }
    }

    private static void EnsureSandboxUserGroupMembership(
        string username,
        WindowsSandboxRunnerStartupContext startupContext)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (!WindowsSandboxUserProvisioner.IsUserInLocalGroup(username, WindowsSandboxPaths.SandboxGroupName))
        {
            ThrowRunnerStartupPreflightFailure(1385, startupContext);
        }
    }

    private static void EnsureSandboxBinUsable(
        string stemCodeHome,
        WindowsSandboxRunnerStartupContext startupContext)
    {
        string sandboxBin = WindowsSandboxPaths.SandboxBinDir(stemCodeHome);
        if (!Directory.Exists(sandboxBin))
        {
            ThrowRunnerStartupPreflightFailure(3, startupContext);
        }

        try
        {
            _ = Directory.EnumerateFileSystemEntries(sandboxBin).Take(1).ToArray();
        }
        catch (UnauthorizedAccessException)
        {
            ThrowRunnerStartupPreflightFailure(5, startupContext);
        }
    }

    private static void EnsureSandboxPipeSecurityDescriptorBuilds(
        string username,
        string domain,
        WindowsSandboxRunnerStartupContext startupContext)
    {
        try
        {
            string sid = ResolveAccountSid(username, domain).Value;
            _ = WindowsSandboxRunnerClient.CreateSandboxUserPipeSecurityDescriptor(sid);
        }
        catch
        {
            ThrowRunnerStartupPreflightFailure(1326, startupContext);
        }
    }

    private static bool TryRecoverRunnerStartup(
        WindowsSandboxExecutionContext context,
        int error)
    {
        WindowsSandboxSetupPayload payload = new()
        {
            Version = WindowsSandboxPaths.SetupVersion,
            StemCodeHome = context.StemCodeHome,
            CommandCwd = context.CommandCwd,
            ReadRoots = [context.CommandCwd, .. WindowsSandboxSetupRoots.PlatformDefaultReadRoots],
            WriteRoots = [],
            DenyWritePaths = [],
            RealUser = Environment.UserName,
            SandboxUsernames =
            [
                WindowsSandboxPaths.OfflineUsername,
                WindowsSandboxPaths.OnlineUsername
            ],
            RefreshOnly = ShouldRefreshOnlyForRunnerStartupError(error)
        };

        try
        {
            WindowsSandboxSetupOrchestrator.RunSetup(
                payload,
                needsElevation: !WindowsSandboxSetupOrchestrator.IsElevated());
            return true;
        }
        catch (OperationCanceledException exception)
        {
            WindowsSandboxLog.Write(context.StemCodeHome, $"runner startup recovery canceled: {exception.Message}");
            throw new InvalidOperationException(
                "Windows sandbox setup elevation was canceled; the command was not run unsandboxed.",
                exception);
        }
        catch (Exception exception)
        {
            WindowsSandboxLog.Write(context.StemCodeHome, $"runner startup recovery failed: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    private static bool ShouldRefreshOnlyForRunnerStartupError(int error)
    {
        return (uint)error switch
        {
            5 or 3 or 267 => true,
            _ => false
        };
    }

    private static SecurityIdentifier ResolveAccountSid(string accountName, string domain)
    {
        NTAccount account = string.IsNullOrWhiteSpace(domain) || domain == "."
            ? new NTAccount(Environment.MachineName, accountName)
            : new NTAccount(domain, accountName);
        return (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
    }

    public static string BuildWindowsCommandLine(ProcessExecutionRequest request)
    {
        return string.Join(
            " ",
            new[] { request.FileName }
                .Concat(request.Arguments)
                .Select(QuoteWindowsArgument));
    }

    private static WindowsSandboxRunnerPayload BuildRunnerPayload(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        bool background)
    {
        return new WindowsSandboxRunnerPayload
        {
            StemCodeHome = context.StemCodeHome,
            CommandCwd = context.CommandCwd,
            Mode = context.Mode == ToolSandboxMode.WorkspaceWrite
                ? ToolSandboxModeDto.WorkspaceWrite
                : ToolSandboxModeDto.ReadOnly,
            UsePrivateDesktop = context.UsePrivateDesktop,
            Background = background,
            FileName = request.FileName,
            Arguments = [.. request.Arguments],
            StandardInput = request.StandardInput,
            WorkingDirectory = request.WorkingDirectory ?? context.CommandCwd,
            MaxOutputCharacters = request.MaxOutputCharacters,
            EnvironmentVariables = request.EnvironmentVariables is null
                ? null
                : new Dictionary<string, string>(request.EnvironmentVariables, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static string EncodeRunnerPayload(WindowsSandboxRunnerPayload payload)
    {
        string json = JsonSerializer.Serialize(payload, WindowsSandboxJsonContext.Default.WindowsSandboxRunnerPayload);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static WindowsSandboxRunnerPayload DecodeRunnerPayload(string payloadB64)
    {
        string json = Encoding.UTF8.GetString(Convert.FromBase64String(payloadB64));
        return JsonSerializer.Deserialize(json, WindowsSandboxJsonContext.Default.WindowsSandboxRunnerPayload)
               ?? throw new InvalidOperationException("Windows sandbox runner payload is invalid.");
    }

    private static string EncodeRunnerResult(WindowsSandboxRunnerResult result)
    {
        string json = JsonSerializer.Serialize(result, WindowsSandboxJsonContext.Default.WindowsSandboxRunnerResult);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static WindowsSandboxRunnerResult DecodeRunnerResult(string payloadB64)
    {
        string json = Encoding.UTF8.GetString(Convert.FromBase64String(payloadB64));
        return JsonSerializer.Deserialize(
                   json,
                   WindowsSandboxJsonContext.Default.WindowsSandboxRunnerResult)
               ?? throw new InvalidOperationException("Windows sandbox runner result payload is invalid.");
    }

    internal static WindowsSandboxLaunchCommand CreateSelfLaunchCommand(string stemCodeHome)
        => WindowsSandboxHelperMaterializer.ResolveSelfLaunchCommand(stemCodeHome);

    internal static string CreateRunnerBootstrapParameters(
        string parametersPrefix,
        string pipeIn,
        string pipeOut)
    {
        return parametersPrefix +
               QuoteWindowsArgument(RunnerCommandArgument) + " " +
               QuoteWindowsArgument("--pipe-in=" + WindowsSandboxRunnerClient.CreatePipeArgument(pipeIn)) + " " +
               QuoteWindowsArgument("--pipe-out=" + WindowsSandboxRunnerClient.CreatePipeArgument(pipeOut));
    }

    internal static bool IsCommandLineTooLongForCreateProcessWithLogonW(int error, string commandLineText)
    {
        return error == 87 && commandLineText.Length > CreateProcessWithLogonWCommandLineLimit;
    }

    public static byte[] BuildEnvironmentBlockBytes(IReadOnlyDictionary<string, string>? environmentVariables)
    {
        return BuildEnvironmentBlockBytes(environmentVariables, stemCodeHome: null);
    }

    private static byte[] BuildEnvironmentBlockBytes(
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? stemCodeHome)
    {
        IReadOnlyDictionary<string, string> normalized = BuildSandboxEnvironmentMap(
            environmentVariables,
            stemCodeHome);

        string block = string.Join(
            '\0',
            normalized
                .OrderBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(static item => $"{item.Key}={item.Value}")) + "\0\0";
        return Encoding.Unicode.GetBytes(block);
    }

    private static IReadOnlyDictionary<string, string> BuildSandboxEnvironmentMap(
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? stemCodeHome)
    {
        Dictionary<string, string> merged = new(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
            {
                merged[key] = value;
            }
        }

        if (environmentVariables is not null)
        {
            foreach (KeyValuePair<string, string> item in environmentVariables)
            {
                if (ProcessEnvironment.ShouldInclude(item.Key))
                {
                    ProcessEnvironment.ValidateVariable(item.Key, item.Value);
                    merged[item.Key] = item.Value;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(stemCodeHome))
        {
            ApplySandboxRuntimeEnvironment(merged, stemCodeHome);
        }

        Dictionary<string, string> normalized = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> item in merged)
        {
            normalized[CanonicalizeWindowsEnvironmentKey(item.Key)] = item.Value;
        }

        return normalized;
    }

    private static void ApplySandboxRuntimeEnvironment(
        IDictionary<string, string> environment,
        string stemCodeHome)
    {
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string systemDir = Environment.SystemDirectory;
        string windowsPowerShellDir = Path.Combine(systemDir, "WindowsPowerShell", "v1.0");
        WindowsSandboxRuntimeLayout layout = EnsureSandboxRuntimeLayout(stemCodeHome);

        environment["USERPROFILE"] = layout.ProfileDir;
        environment["HOME"] = layout.ProfileDir;
        environment["APPDATA"] = layout.RoamingDir;
        environment["LOCALAPPDATA"] = layout.LocalAppDataDir;
        environment["TEMP"] = layout.TempDir;
        environment["TMP"] = layout.TempDir;
        environment["NPM_CONFIG_CACHE"] = layout.NpmCacheDir;
        environment["COREPACK_HOME"] = layout.CorepackHomeDir;
        if (!string.IsNullOrWhiteSpace(windowsDir))
        {
            environment["SystemRoot"] = windowsDir;
            environment["windir"] = windowsDir;
            environment["ComSpec"] = Path.Combine(systemDir, "cmd.exe");
        }

        string pathValue = environment.TryGetValue("PATH", out string? existingPath) && !string.IsNullOrWhiteSpace(existingPath)
            ? existingPath
            : string.Empty;
        string[] requiredPathPrefixes = [windowsPowerShellDir, systemDir, windowsDir];
        foreach (string prefix in requiredPathPrefixes.Reverse())
        {
            if (!string.IsNullOrWhiteSpace(prefix) &&
                !pathValue.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Any(existing => string.Equals(
                        existing.Trim(),
                        prefix,
                        StringComparison.OrdinalIgnoreCase)))
            {
                pathValue = string.IsNullOrWhiteSpace(pathValue)
                    ? prefix
                    : prefix + ";" + pathValue;
            }
        }

        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            environment["Path"] = pathValue;
        }

        environment.TryAdd("PATHEXT", ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC");
        environment["PSModulePath"] = BuildPathVariable(
            environment.TryGetValue("PSModulePath", out string? existingPsModulePath)
                ? existingPsModulePath
                : string.Empty,
            [
                layout.WindowsPowerShellModulesDir,
                layout.PowerShellModulesDir
            ]);

        string? root = Path.GetPathRoot(layout.ProfileDir);
        if (!string.IsNullOrWhiteSpace(root) && root!.Length >= 2)
        {
            environment["HOMEDRIVE"] = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            environment["HOMEPATH"] = layout.ProfileDir[root.Length..];
        }
    }

    internal static async Task<ProcessExecutionResult> ExecuteWithStartupRetryAsync(
        Func<CancellationToken, Task<ProcessExecutionResult>> launcher,
        string stemCodeHome,
        CancellationToken cancellationToken)
    {
        TimeSpan[] retryDelays =
        [
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(750),
            TimeSpan.FromSeconds(2)
        ];

        ProcessExecutionResult result = new(0, string.Empty, string.Empty);
        for (int attempt = 0; attempt < retryDelays.Length; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (attempt > 0)
            {
                EnsureSandboxRuntimeLayout(stemCodeHome);
                WindowsSandboxLog.Write(
                    stemCodeHome,
                    $"command startup retry: attempt={attempt + 1}, previous_exit_code={result.ExitCode}, stdout_length={result.StandardOutput.Length}, stderr_length={result.StandardError.Length}, delay_ms={(int)retryDelays[attempt].TotalMilliseconds}");
                if (retryDelays[attempt] > TimeSpan.Zero)
                {
                    await Task.Delay(retryDelays[attempt], cancellationToken);
                }
            }

            result = await launcher(cancellationToken);
            if (result.ExitCode != StatusDllInitFailed)
            {
                return result;
            }
        }

        return result;
    }

    internal static WindowsSandboxRuntimeLayout EnsureSandboxRuntimeLayout(string stemCodeHome)
    {
        WindowsSandboxPaths.EnsureStateDirectories(stemCodeHome);

        string runtimeDir = WindowsSandboxPaths.SandboxRuntimeDir(stemCodeHome);
        string profileDir = WindowsSandboxPaths.SandboxRuntimeProfileDir(stemCodeHome);
        string tempDir = WindowsSandboxPaths.SandboxRuntimeTempDir(stemCodeHome);
        string appDataDir = Path.Combine(profileDir, "AppData");
        string roamingDir = Path.Combine(appDataDir, "Roaming");
        string localAppDataDir = Path.Combine(appDataDir, "Local");
        string documentsDir = Path.Combine(profileDir, "Documents");
        string desktopDir = Path.Combine(profileDir, "Desktop");
        string roamingMicrosoftDir = Path.Combine(roamingDir, "Microsoft");
        string roamingWindowsPowerShellDir = Path.Combine(roamingMicrosoftDir, "Windows", "PowerShell");
        string roamingPowerShellDir = Path.Combine(roamingMicrosoftDir, "PowerShell");
        string roamingCryptoDir = Path.Combine(roamingMicrosoftDir, "Crypto");
        string roamingProtectDir = Path.Combine(roamingMicrosoftDir, "Protect");
        string roamingCredentialsDir = Path.Combine(roamingMicrosoftDir, "Credentials");
        string localMicrosoftDir = Path.Combine(localAppDataDir, "Microsoft");
        string localWindowsPowerShellDir = Path.Combine(localMicrosoftDir, "Windows", "PowerShell");
        string localPowerShellDir = Path.Combine(localMicrosoftDir, "PowerShell");
        string localCredentialsDir = Path.Combine(localMicrosoftDir, "Credentials");
        string npmCacheDir = Path.Combine(localAppDataDir, "npm-cache");
        string npmRoamingDir = Path.Combine(roamingDir, "npm");
        string corepackHomeDir = Path.Combine(localAppDataDir, "Corepack");
        string windowsPowerShellModulesDir = Path.Combine(documentsDir, "WindowsPowerShell", "Modules");
        string powerShellModulesDir = Path.Combine(documentsDir, "PowerShell", "Modules");

        string[] writableDirectories =
        [
            profileDir,
            tempDir,
            appDataDir,
            roamingDir,
            localAppDataDir,
            documentsDir,
            desktopDir,
            roamingMicrosoftDir,
            roamingWindowsPowerShellDir,
            roamingPowerShellDir,
            roamingCryptoDir,
            roamingProtectDir,
            roamingCredentialsDir,
            localMicrosoftDir,
            localWindowsPowerShellDir,
            localPowerShellDir,
            localCredentialsDir,
            npmCacheDir,
            npmRoamingDir,
            corepackHomeDir,
            windowsPowerShellModulesDir,
            powerShellModulesDir
        ];

        foreach (string path in writableDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(path);
        }

        return new WindowsSandboxRuntimeLayout(
            runtimeDir,
            profileDir,
            tempDir,
            roamingDir,
            localAppDataDir,
            documentsDir,
            desktopDir,
            npmCacheDir,
            corepackHomeDir,
            windowsPowerShellModulesDir,
            powerShellModulesDir,
            writableDirectories.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static string BuildPathVariable(
        string existingValue,
        IEnumerable<string> requiredPrefixes)
    {
        string pathValue = existingValue;
        foreach (string prefix in requiredPrefixes.Reverse())
        {
            if (!string.IsNullOrWhiteSpace(prefix) &&
                !pathValue.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Any(existing => string.Equals(
                        existing.Trim(),
                        prefix,
                        StringComparison.OrdinalIgnoreCase)))
            {
                pathValue = string.IsNullOrWhiteSpace(pathValue)
                    ? prefix
                    : prefix + ";" + pathValue;
            }
        }

        return pathValue;
    }

    private static string CanonicalizeWindowsEnvironmentKey(string key)
    {
        return key.ToUpperInvariant() switch
        {
            "PATH" => "Path",
            "PATHEXT" => "PATHEXT",
            "SYSTEMROOT" => "SystemRoot",
            "WINDIR" => "windir",
            "COMSPEC" => "ComSpec",
            "USERPROFILE" => "USERPROFILE",
            "HOME" => "HOME",
            "APPDATA" => "APPDATA",
            "LOCALAPPDATA" => "LOCALAPPDATA",
            "TEMP" => "TEMP",
            "TMP" => "TMP",
            "HOMEDRIVE" => "HOMEDRIVE",
            "HOMEPATH" => "HOMEPATH",
            "PSMODULEPATH" => "PSModulePath",
            "NPM_CONFIG_CACHE" => "NPM_CONFIG_CACHE",
            "COREPACK_HOME" => "COREPACK_HOME",
            _ => key
        };
    }

    private static ProcessExecutionRequest MaterializeExternalExecutableIfNeeded(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context)
    {
        if (!Path.IsPathFullyQualified(request.FileName) || !File.Exists(request.FileName))
        {
            return request;
        }

        string executablePath = Path.GetFullPath(request.FileName);
        if (IsUnderPath(executablePath, context.CommandCwd) ||
            IsUnderPath(executablePath, context.PolicyCwd) ||
            context.WritableRoots.Any(root => IsUnderPath(executablePath, root)))
        {
            return request;
        }

        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (IsUnderPath(executablePath, windowsDirectory) ||
            IsUnderPath(executablePath, context.StemCodeHome))
        {
            return request;
        }

        string materializedPath = WindowsSandboxHelperMaterializer.MaterializeExternalExecutable(
            context.StemCodeHome,
            executablePath);
        return request with { FileName = materializedPath };
    }

    private static bool IsUnderPath(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        string fullPath = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(fullRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void PrepareAcls(
        WindowsSandboxExecutionContext context,
        WindowsCapabilitySids capabilitySids,
        string workspaceSid,
        string sandboxGroupSid,
        WindowsAllowDenyPaths paths,
        List<(string Path, string Sid, FileSystemRights Rights, AccessControlType Type)> temporaryAces,
        CancellationToken cancellationToken)
    {
        FileSystemRights readExecute = FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory;
        cancellationToken.ThrowIfCancellationRequested();
        WindowsSandboxAcl.AllowNulDevice(capabilitySids.Readonly);
        // Persistent grants: adding an inheritable ACE to a directory makes Windows re-propagate
        // inheritance through the entire subtree, and revoking it walks the tree again. Doing that
        // per command cost tens of seconds on real workspaces (node_modules, bin/obj). These ACEs
        // only name StemCode's sandbox identities and are idempotent (AddAllowAce skips an existing
        // equivalent rule), so they are applied once and kept instead of revoked after each command.
        PrepareRuntimeProfileAcls(context.StemCodeHome, capabilitySids, sandboxGroupSid);
        WindowsSandboxAcl.AddAllowAce(context.CommandCwd, sandboxGroupSid, readExecute);
        WindowsSandboxAcl.AddAllowAce(context.CommandCwd, capabilitySids.Readonly, readExecute);
        // Grant explicit read/execute to platform default system directories.
        // These are already readable by Everyone/Users - the explicit ACEs are
        // defense-in-depth for restricted tokens that strip inherited group memberships.
        // If the caller lacks WRITE_DAC (e.g. non-elevated test host), skip the
        // attempts entirely because probing protected roots can be very slow.
        if (ShouldGrantPlatformRootAcls())
        {
            foreach (string platformRoot in WindowsSandboxSetupRoots.PlatformDefaultReadRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.Exists(platformRoot) && !File.Exists(platformRoot))
                {
                    continue;
                }

                try
                {
                    WindowsSandboxAcl.AddAllowAce(platformRoot, sandboxGroupSid, readExecute);
                    temporaryAces.Add((platformRoot, sandboxGroupSid, readExecute, AccessControlType.Allow));
                }
                catch (Exception aceException)
                {
                    WindowsSandboxLog.Write(context.StemCodeHome,
                        $"skipped platform root ACE for {platformRoot}: {aceException.GetType().Name}: {aceException.Message}");
                }
            }
        }
        else
        {
            WindowsSandboxLog.Write(context.StemCodeHome, "skipped platform root ACE grants: process is not elevated");
        }

        // Read denials come from the workspace restriction policy and must apply in every
        // sandbox mode, including read-only, because the workspace read grant above is
        // recursive. Windows canonical ACL ordering places these explicit deny entries ahead of
        // the inherited allow entries, so the deny wins for the restricted subtree.
        ApplyRestrictedReadAcls(
            context,
            capabilitySids,
            workspaceSid,
            sandboxGroupSid,
            paths,
            temporaryAces,
            cancellationToken);

        if (context.Mode != ToolSandboxMode.WorkspaceWrite)
        {
            return;
        }

        foreach (string path in paths.Allow)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileSystemRights writeRights = FileSystemRights.Modify | FileSystemRights.ReadAndExecute;
            bool isCommandCwd = string.Equals(
                WindowsCapabilitySidStore.CanonicalPathKey(path),
                WindowsCapabilitySidStore.CanonicalPathKey(context.CommandCwd),
                StringComparison.OrdinalIgnoreCase);
            string sid = isCommandCwd
                ? workspaceSid
                : capabilitySids.Workspace;
            WindowsSandboxAcl.AddAllowAce(path, sandboxGroupSid, writeRights);
            WindowsSandboxAcl.AddAllowAce(path, sid, writeRights);

            // The command cwd is bound to its own per-directory workspace SID, which only tokens
            // created for that same cwd carry, so keeping it does not let other workspaces write
            // here. Roots granted to the shared Workspace capability SID stay temporary to
            // preserve cross-workspace isolation.
            if (!isCommandCwd)
            {
                temporaryAces.Add((path, sandboxGroupSid, writeRights, AccessControlType.Allow));
                temporaryAces.Add((path, sid, writeRights, AccessControlType.Allow));
            }
        }

        foreach (string path in paths.Deny)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WindowsSandboxAcl.AddDenyWriteAce(path, workspaceSid);
            WindowsSandboxAcl.AddDenyWriteAce(path, capabilitySids.Workspace);
        }
    }

    /// <summary>
    /// Applies read-deny ACEs for restricted workspace paths to every sandbox identity, so a
    /// restricted path is unreadable even though the workspace root is granted recursive read.
    /// </summary>
    private static void ApplyRestrictedReadAcls(
        WindowsSandboxExecutionContext context,
        WindowsCapabilitySids capabilitySids,
        string workspaceSid,
        string sandboxGroupSid,
        WindowsAllowDenyPaths paths,
        List<(string Path, string Sid, FileSystemRights Rights, AccessControlType Type)> temporaryAces,
        CancellationToken cancellationToken)
    {
        if (paths.DenyRead.Count == 0)
        {
            return;
        }

        string[] sandboxSids =
        [
            sandboxGroupSid,
            capabilitySids.Readonly,
            capabilitySids.Workspace,
            workspaceSid
        ];

        foreach (string path in paths.DenyRead)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string sid in sandboxSids.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    WindowsSandboxAcl.AddDenyReadAce(path, sid);
                    temporaryAces.Add((path, sid, WindowsSandboxAcl.DenyReadRights, AccessControlType.Deny));
                }
                catch (Exception exception)
                {
                    // A restricted path that cannot be locked down must not silently look
                    // enforced, so surface it instead of continuing quietly.
                    WindowsSandboxLog.Write(
                        context.StemCodeHome,
                        $"failed to deny read on restricted path {path} for {sid}: {exception.GetType().Name}: {exception.Message}");
                    throw new InvalidOperationException(
                        $"Unable to apply the sandbox read restriction for '{path}'. The command was not started because the restriction could not be enforced.",
                        exception);
                }
            }
        }
    }

    private static bool ShouldGrantPlatformRootAcls()
    {
        return WindowsSandboxSetupOrchestrator.IsElevated();
    }

    private static void PrepareRuntimeProfileAcls(
        string stemCodeHome,
        WindowsCapabilitySids capabilitySids,
        string sandboxGroupSid)
    {
        WindowsSandboxRuntimeLayout layout = EnsureSandboxRuntimeLayout(stemCodeHome);
        string sandboxDir = WindowsSandboxPaths.SandboxDir(stemCodeHome);
        string sandboxSecretsDir = WindowsSandboxPaths.SandboxSecretsDir(stemCodeHome);

        (string Path, FileSystemRights Rights)[] paths =
        [
            (stemCodeHome, FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory),
            (sandboxDir, FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory),
            (sandboxSecretsDir, FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory),
            .. layout.WritableDirectories.Select(static path => (path, FileSystemRights.Modify | FileSystemRights.ReadAndExecute))
        ];
        string[] readableFiles =
        [
            WindowsSandboxPaths.CapSidFile(stemCodeHome),
            WindowsSandboxPaths.SetupMarkerPath(stemCodeHome),
            WindowsSandboxPaths.SandboxUsersPath(stemCodeHome)
        ];

        string offlineUserSid = ResolveAccountSid(WindowsSandboxPaths.OfflineUsername, ".").Value;
        string onlineUserSid = ResolveAccountSid(WindowsSandboxPaths.OnlineUsername, ".").Value;
        string[] sids =
        [
            sandboxGroupSid,
            offlineUserSid,
            onlineUserSid,
            capabilitySids.Readonly,
            capabilitySids.Workspace
        ];
        foreach ((string path, FileSystemRights rights) in paths)
        {
            foreach (string sid in sids)
            {
                WindowsSandboxAcl.AddAllowAce(path, sid, rights);
            }
        }

        const FileSystemRights fileReadRights = FileSystemRights.ReadAndExecute;
        foreach (string filePath in readableFiles.Where(File.Exists))
        {
            foreach (string sid in sids)
            {
                WindowsSandboxAcl.AddAllowAce(filePath, sid, fileReadRights);
            }
        }
    }

    internal static string[] SandboxGroupSids()
    {
        return WindowsSandboxPaths.SandboxGroupNames()
            .Select(groupName => new System.Security.Principal.NTAccount(
                    Environment.MachineName,
                    groupName)
                .Translate(typeof(System.Security.Principal.SecurityIdentifier))
                .Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static async Task<ProcessExecutionResult> LaunchWithCreateProcessAsUserAsync(
        ProcessExecutionRequest request,
        WindowsSandboxToken token,
        WindowsSandboxExecutionContext context,
        CancellationToken cancellationToken)
    {
        WindowsSandboxNative.SecurityAttributes inheritablePipeAttributes = new()
        {
            nLength = Marshal.SizeOf<WindowsSandboxNative.SecurityAttributes>(),
            bInheritHandle = true
        };

        if (!WindowsSandboxNative.CreatePipe(out SafeFileHandle stdinRead, out SafeFileHandle stdinWrite, ref inheritablePipeAttributes, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe stdin failed.");
        }

        if (!WindowsSandboxNative.CreatePipe(out SafeFileHandle stdoutRead, out SafeFileHandle stdoutWrite, ref inheritablePipeAttributes, 0))
        {
            stdinRead.Dispose();
            stdinWrite.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe stdout failed.");
        }

        if (!WindowsSandboxNative.CreatePipe(out SafeFileHandle stderrRead, out SafeFileHandle stderrWrite, ref inheritablePipeAttributes, 0))
        {
            stdinRead.Dispose();
            stdinWrite.Dispose();
            stdoutRead.Dispose();
            stdoutWrite.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe stderr failed.");
        }

        IntPtr environmentBlock = IntPtr.Zero;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr handleList = IntPtr.Zero;
        WindowsSandboxNative.ProcessInformation processInformation = default;
        using WindowsSandboxDesktop desktop = WindowsSandboxDesktop.Prepare(context.UsePrivateDesktop);

        try
        {
            WindowsSandboxNative.SetHandleInformation(stdinWrite, HandleFlagInherit, 0);
            WindowsSandboxNative.SetHandleInformation(stdoutRead, HandleFlagInherit, 0);
            WindowsSandboxNative.SetHandleInformation(stderrRead, HandleFlagInherit, 0);

            byte[] environmentBytes = BuildEnvironmentBlockBytes(request.EnvironmentVariables, context.StemCodeHome);
            environmentBlock = Marshal.AllocHGlobal(environmentBytes.Length);
            Marshal.Copy(environmentBytes, 0, environmentBlock, environmentBytes.Length);

            SafeFileHandle[] inheritedHandles = [stdinRead, stdoutWrite, stderrWrite];
            attributeList = CreateHandleListAttribute(inheritedHandles, out handleList);
            WindowsSandboxNative.StartupInfoEx startupInfo = new()
            {
                StartupInfo =
                {
                    cb = Marshal.SizeOf<WindowsSandboxNative.StartupInfoEx>(),
                    dwFlags = WindowsSandboxNative.StartfUseStdHandles,
                    hStdInput = stdinRead.DangerousGetHandle(),
                    hStdOutput = stdoutWrite.DangerousGetHandle(),
                    hStdError = stderrWrite.DangerousGetHandle(),
                    lpDesktop = desktop.DesktopName
                },
                lpAttributeList = attributeList
            };

            string commandLineText = BuildWindowsCommandLine(request);
            WindowsSandboxLog.Write(context.StemCodeHome, $"restricted child launch: desktop={desktop.DesktopName}");
            processInformation = CreateSandboxedProcess(
                token,
                commandLineText,
                request.WorkingDirectory ?? context.CommandCwd,
                environmentBlock,
                startupInfo,
                context.StemCodeHome);

            stdinRead.Dispose();
            stdoutWrite.Dispose();
            stderrWrite.Dispose();

            Task<string> stdoutTask = ReadToEndCappedAsync(stdoutRead, request.MaxOutputCharacters, cancellationToken);
            Task<string> stderrTask = ReadToEndCappedAsync(stderrRead, request.MaxOutputCharacters, cancellationToken);
            Task stdinTask = WriteStandardInputAsync(stdinWrite, request.StandardInput, cancellationToken);

            int exitCode = await WaitForExitAsync(processInformation.hProcess, cancellationToken);
            await stdinTask;
            return new ProcessExecutionResult(exitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            if (processInformation.hProcess != IntPtr.Zero)
            {
                WindowsSandboxNative.TerminateProcess(processInformation.hProcess, 1);
            }

            throw;
        }
        finally
        {
            stdinRead.Dispose();
            stdinWrite.Dispose();
            stdoutRead.Dispose();
            stdoutWrite.Dispose();
            stderrRead.Dispose();
            stderrWrite.Dispose();
            FreeAttributeList(attributeList);
            if (handleList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(handleList);
            }

            if (environmentBlock != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(environmentBlock);
            }

            if (processInformation.hThread != IntPtr.Zero)
            {
                WindowsSandboxNative.CloseHandle(processInformation.hThread);
            }

            if (processInformation.hProcess != IntPtr.Zero)
            {
                WindowsSandboxNative.CloseHandle(processInformation.hProcess);
            }
        }
    }

    private static IntPtr CreateHandleListAttribute(SafeFileHandle[] handles, out IntPtr handleList)
    {
        IntPtr size = IntPtr.Zero;
        _ = WindowsSandboxNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList size query failed.");
        }

        IntPtr attributeList = Marshal.AllocHGlobal(size);
        bool initialized = false;
        handleList = IntPtr.Zero;
        try
        {
            if (!WindowsSandboxNative.InitializeProcThreadAttributeList(attributeList, 1, 0, ref size))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");
            }

            initialized = true;
            handleList = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
            for (int index = 0; index < handles.Length; index++)
            {
                Marshal.WriteIntPtr(handleList, index * IntPtr.Size, handles[index].DangerousGetHandle());
            }

            if (!WindowsSandboxNative.UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    WindowsSandboxNative.ProcThreadAttributeHandleList,
                    handleList,
                    (IntPtr)(IntPtr.Size * handles.Length),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute handle list failed.");
            }

            return attributeList;
        }
        catch
        {
            if (initialized)
            {
                WindowsSandboxNative.DeleteProcThreadAttributeList(attributeList);
            }

            Marshal.FreeHGlobal(attributeList);
            if (handleList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(handleList);
                handleList = IntPtr.Zero;
            }

            throw;
        }
    }

    private static WindowsSandboxNative.ProcessInformation CreateSandboxedProcess(
        WindowsSandboxToken token,
        string commandLineText,
        string workingDirectory,
        IntPtr environmentBlock,
        WindowsSandboxNative.StartupInfoEx startupInfo,
        string? stemCodeHome = null)
    {
        StringBuilder commandLine = new(commandLineText, commandLineText.Length + 1);
        bool created = WindowsSandboxNative.CreateProcessAsUser(
            token.Handle,
            null,
            commandLine,
            IntPtr.Zero,
            IntPtr.Zero,
            true,
            RestrictedChildCreationFlags(includeExtendedStartupInfo: true),
            environmentBlock,
            workingDirectory,
            ref startupInfo,
            out WindowsSandboxNative.ProcessInformation processInformation);
        if (created)
        {
            if (!string.IsNullOrWhiteSpace(stemCodeHome))
            {
                WindowsSandboxLog.Write(stemCodeHome, "restricted child launch path: CreateProcessAsUser");
            }

            return processInformation;
        }

        int createProcessAsUserError = Marshal.GetLastWin32Error();
        if ((uint)createProcessAsUserError != WindowsSandboxNative.ErrorPrivilegeNotHeld)
        {
            throw new Win32Exception(
                createProcessAsUserError,
                $"CreateProcessAsUserW failed with Win32 {createProcessAsUserError} for '{commandLineText}'.");
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(stemCodeHome))
            {
                WindowsSandboxLog.Write(stemCodeHome, $"restricted child launch path: CreateProcessWithTokenW fallback after {createProcessAsUserError}");
            }

            return CreateSandboxedProcessWithToken(
                token,
                commandLineText,
                workingDirectory,
                environmentBlock,
                startupInfo.StartupInfo);
        }
        catch (Win32Exception fallbackException)
        {
            throw new Win32Exception(
                fallbackException.NativeErrorCode,
                $"CreateProcessAsUserW failed with Win32 {createProcessAsUserError}; CreateProcessWithTokenW fallback failed with Win32 {fallbackException.NativeErrorCode} for '{commandLineText}'.");
        }
    }

    private static WindowsSandboxNative.ProcessInformation CreateSandboxedProcessWithToken(
        WindowsSandboxToken token,
        string commandLineText,
        string workingDirectory,
        IntPtr environmentBlock,
        WindowsSandboxNative.StartupInfo startupInfo)
    {
        StringBuilder commandLine = new(commandLineText, commandLineText.Length + 1);
        bool created = WindowsSandboxNative.CreateProcessWithTokenW(
            token.Handle,
            0,
            null,
            commandLine,
            RestrictedChildCreationFlags(includeExtendedStartupInfo: false),
            environmentBlock,
            workingDirectory,
            ref startupInfo,
            out WindowsSandboxNative.ProcessInformation processInformation);
        if (!created)
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(
                error,
                $"CreateProcessWithTokenW failed with Win32 {error} for '{commandLineText}'.");
        }

        return processInformation;
    }

    internal static uint RestrictedChildCreationFlags(bool includeExtendedStartupInfo)
    {
        uint flags = WindowsSandboxNative.CreateUnicodeEnvironment;
        if (includeExtendedStartupInfo)
        {
            flags |= WindowsSandboxNative.ExtendedStartupInfoPresent;
        }

        return flags;
    }

    private static void FreeAttributeList(IntPtr attributeList)
    {
        if (attributeList == IntPtr.Zero)
        {
            return;
        }

        WindowsSandboxNative.DeleteProcThreadAttributeList(attributeList);
        Marshal.FreeHGlobal(attributeList);
    }

    private static async Task<int> WaitForExitAsync(IntPtr processHandle, CancellationToken cancellationToken)
    {
        while (true)
        {
            uint waitResult = WindowsSandboxNative.WaitForSingleObject(processHandle, 50);
            if (waitResult == WindowsSandboxNative.WaitObject0)
            {
                if (!WindowsSandboxNative.GetExitCodeProcess(processHandle, out uint exitCode))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetExitCodeProcess failed.");
                }

                return unchecked((int)exitCode);
            }

            if (waitResult == WindowsSandboxNative.WaitFailed)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WaitForSingleObject failed.");
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    private static async Task WriteStandardInputAsync(
        SafeFileHandle stdinWrite,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        await using FileStream stream = new(stdinWrite, FileAccess.Write, BufferSize, isAsync: false);
        if (!string.IsNullOrEmpty(standardInput))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(standardInput);
            await stream.WriteAsync(bytes, cancellationToken);
        }
    }

    private static async Task RunPipeRunnerAsync(
        string pipeIn,
        string pipeOut,
        CancellationToken cancellationToken)
    {
        using NamedPipeClientStream inboundClient = WindowsSandboxRunnerClient.CreateInboundClient(pipeIn);
        using NamedPipeClientStream outboundClient = WindowsSandboxRunnerClient.CreateOutboundClient(pipeOut);
        await Task.WhenAll(
            inboundClient.ConnectAsync(cancellationToken),
            outboundClient.ConnectAsync(cancellationToken));

        WindowsSandboxIpcMessage requestMessage = await WindowsSandboxFramedIpc.ReadAsync(inboundClient, cancellationToken);
        if (requestMessage.Kind != WindowsSandboxIpcMessageKind.SpawnRequest ||
            string.IsNullOrWhiteSpace(requestMessage.PayloadBase64))
        {
            throw new InvalidOperationException("Windows sandbox runner received an invalid spawn request.");
        }

        WindowsSandboxRunnerPayload payload = DecodeRunnerPayload(requestMessage.PayloadBase64);
        await WindowsSandboxFramedIpc.WriteAsync(
            outboundClient,
            new WindowsSandboxIpcMessage
            {
                Kind = WindowsSandboxIpcMessageKind.SpawnReady
            },
            cancellationToken);

        try
        {
            ProcessExecutionRequest request = new(
                payload.FileName,
                payload.Arguments,
                payload.StandardInput,
                payload.WorkingDirectory,
                payload.MaxOutputCharacters,
                payload.EnvironmentVariables);
            ToolSandboxMode mode = payload.Mode == ToolSandboxModeDto.WorkspaceWrite
                ? ToolSandboxMode.WorkspaceWrite
                : ToolSandboxMode.ReadOnly;
            WindowsSandboxExecutionContext context = new(
                mode,
                payload.StemCodeHome,
                payload.CommandCwd,
                payload.CommandCwd,
                [],
                IncludeTempEnvironmentVariables: true,
                UsePrivateDesktop: payload.UsePrivateDesktop);

            if (payload.Background)
            {
                await RunSandboxUserChildStreamingAsync(
                    request,
                    context,
                    inboundClient,
                    outboundClient,
                    cancellationToken);
                return;
            }

            ProcessExecutionResult result = await RunSandboxUserChildBufferedAsync(
                request,
                context,
                inboundClient,
                cancellationToken);
            await WindowsSandboxFramedIpc.WriteAsync(
                outboundClient,
                new WindowsSandboxIpcMessage
                {
                    Kind = WindowsSandboxIpcMessageKind.Exit,
                    ExitCode = result.ExitCode,
                    PayloadBase64 = EncodeRunnerResult(
                        new WindowsSandboxRunnerResult
                        {
                            ExitCode = result.ExitCode,
                            Stdout = result.StandardOutput,
                            Stderr = result.StandardError
                        })
                },
                cancellationToken);
        }
        catch (Exception exception)
        {
            await WindowsSandboxFramedIpc.WriteAsync(
                outboundClient,
                new WindowsSandboxIpcMessage
                {
                    Kind = WindowsSandboxIpcMessageKind.Error,
                    Error = $"{exception.GetType().Name}: {exception.Message}"
                },
                cancellationToken);
        }
    }

    private static async Task<ProcessExecutionResult> RunSandboxUserChildBufferedAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        Stream inboundClient,
        CancellationToken cancellationToken)
    {
        // The helper already runs as the dedicated sandbox user with ACLs prepared for the
        // selected policy. Launch the child directly under that identity so Node/PowerShell do
        // not need to survive an extra nested restricted-token initialization step.
        ProcessExecutionRequest sandboxedRequest = request with
        {
            EnvironmentVariables = BuildSandboxEnvironmentMap(
                request.EnvironmentVariables,
                context.StemCodeHome)
        };

        WindowsSandboxLog.Write(context.StemCodeHome, "restricted child launch path: sandbox-user-direct");

        using Process process = new()
        {
            StartInfo = CreateChildStartInfo(sandboxedRequest, redirectStandardInput: true),
            EnableRaisingEvents = true
        };

        process.Start();

        Task<string> standardOutputTask = ReadToEndCappedAsync(
            process.StandardOutput,
            request.MaxOutputCharacters,
            cancellationToken);
        Task<string> standardErrorTask = ReadToEndCappedAsync(
            process.StandardError,
            request.MaxOutputCharacters,
            cancellationToken);

        if (request.StandardInput is not null)
        {
            await process.StandardInput.WriteAsync(request.StandardInput.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
        }

        process.StandardInput.Close();

        using CancellationTokenSource terminateListenerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task terminateListenerTask = ListenForTerminateAsync(
            inboundClient,
            process,
            terminateListenerCts.Token);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TryKillChild(process);
        }

        terminateListenerCts.Cancel();

        try
        {
            await terminateListenerTask;
        }
        catch
        {
        }

        return new ProcessExecutionResult(
            TryGetChildExitCode(process),
            await standardOutputTask,
            await standardErrorTask);
    }

    private static async Task RunSandboxUserChildStreamingAsync(
        ProcessExecutionRequest request,
        WindowsSandboxExecutionContext context,
        Stream inboundClient,
        Stream outboundClient,
        CancellationToken cancellationToken)
    {
        // Already running as the dedicated sandbox user with ACLs prepared. Launch the child directly
        // and stream its stdout/stderr back to the host over the outbound pipe so the host can surface
        // incremental output for a long-running background terminal.
        ProcessExecutionRequest sandboxedRequest = request with
        {
            EnvironmentVariables = BuildSandboxEnvironmentMap(
                request.EnvironmentVariables,
                context.StemCodeHome)
        };

        WindowsSandboxLog.Write(context.StemCodeHome, "background child launch path: sandbox-user-direct (streaming)");

        using SemaphoreSlim writeLock = new(1, 1);
        using Process process = new()
        {
            StartInfo = CreateChildStartInfo(sandboxedRequest, redirectStandardInput: false),
            EnableRaisingEvents = true
        };

        try
        {
            process.Start();
        }
        catch (Exception exception)
        {
            await WriteFramedAsync(
                outboundClient,
                writeLock,
                new WindowsSandboxIpcMessage
                {
                    Kind = WindowsSandboxIpcMessageKind.Error,
                    ExitCode = 126,
                    Error = $"Unable to start sandboxed background command '{sandboxedRequest.FileName}': {exception.Message}"
                },
                cancellationToken);
            return;
        }

        using CancellationTokenSource terminateListenerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task standardOutputTask = PumpChildStreamAsync(
            process.StandardOutput,
            WindowsSandboxOutputStream.Stdout,
            outboundClient,
            writeLock,
            cancellationToken);
        Task standardErrorTask = PumpChildStreamAsync(
            process.StandardError,
            WindowsSandboxOutputStream.Stderr,
            outboundClient,
            writeLock,
            cancellationToken);
        Task terminateListenerTask = ListenForTerminateAsync(
            inboundClient,
            process,
            terminateListenerCts.Token);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TryKillChild(process);
        }

        terminateListenerCts.Cancel();

        try
        {
            await Task.WhenAll(standardOutputTask, standardErrorTask);
        }
        catch
        {
        }

        try
        {
            await terminateListenerTask;
        }
        catch
        {
        }

        int exitCode = TryGetChildExitCode(process);
        await WriteFramedAsync(
            outboundClient,
            writeLock,
            new WindowsSandboxIpcMessage
            {
                Kind = WindowsSandboxIpcMessageKind.Exit,
                ExitCode = exitCode,
                PayloadBase64 = EncodeRunnerResult(new WindowsSandboxRunnerResult { ExitCode = exitCode })
            },
            cancellationToken);
    }

    private static ProcessStartInfo CreateChildStartInfo(
        ProcessExecutionRequest request,
        bool redirectStandardInput)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = request.FileName,
            RedirectStandardInput = redirectStandardInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        foreach (string argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (request.EnvironmentVariables is not null)
        {
            startInfo.Environment.Clear();
            foreach (KeyValuePair<string, string> environmentVariable in request.EnvironmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(environmentVariable.Key))
                {
                    startInfo.Environment[environmentVariable.Key] = environmentVariable.Value;
                }
            }
        }

        return startInfo;
    }

    private static async Task PumpChildStreamAsync(
        TextReader reader,
        WindowsSandboxOutputStream stream,
        Stream outboundClient,
        SemaphoreSlim writeLock,
        CancellationToken cancellationToken)
    {
        char[] buffer = new char[BufferSize];
        while (true)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
            {
                return;
            }

            if (read == 0)
            {
                return;
            }

            string chunk = new(buffer, 0, read);
            string payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(chunk));
            try
            {
                await WriteFramedAsync(
                    outboundClient,
                    writeLock,
                    new WindowsSandboxIpcMessage
                    {
                        Kind = WindowsSandboxIpcMessageKind.Output,
                        Stream = stream,
                        PayloadBase64 = payloadB64
                    },
                    cancellationToken);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private static async Task ListenForTerminateAsync(
        Stream inboundClient,
        Process process,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                WindowsSandboxIpcMessage message = await WindowsSandboxFramedIpc.ReadAsync(inboundClient, cancellationToken);
                if (message.Kind == WindowsSandboxIpcMessageKind.Terminate)
                {
                    TryKillChild(process);
                    return;
                }
            }
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or EndOfStreamException or IOException or ObjectDisposedException or InvalidDataException)
        {
        }
    }

    private static async Task WriteFramedAsync(
        Stream stream,
        SemaphoreSlim writeLock,
        WindowsSandboxIpcMessage message,
        CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken);
        try
        {
            await WindowsSandboxFramedIpc.WriteAsync(stream, message, cancellationToken);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static void TryKillChild(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    private static int TryGetChildExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return 137;
        }
    }

    private static async Task<string> ReadToEndCappedAsync(
        SafeFileHandle handle,
        int? maxCharacters,
        CancellationToken cancellationToken)
    {
        await using FileStream stream = new(handle, FileAccess.Read, BufferSize, isAsync: false);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return await ReadToEndCappedAsync(
            reader,
            maxCharacters,
            cancellationToken);
    }

    private static async Task<string> ReadToEndCappedAsync(
        TextReader reader,
        int? maxCharacters,
        CancellationToken cancellationToken)
    {
        char[] buffer = new char[BufferSize];
        StringBuilder builder = new();
        bool truncated = false;
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (maxCharacters is null)
            {
                builder.Append(buffer, 0, read);
                continue;
            }

            int remaining = maxCharacters.Value - builder.Length;
            if (remaining <= 0)
            {
                truncated = true;
                continue;
            }

            int take = Math.Min(remaining, read);
            builder.Append(buffer, 0, take);
            truncated |= take < read;
        }

        if (truncated && maxCharacters is > 3)
        {
            builder.Length = maxCharacters.Value - 3;
            builder.Append("...");
        }

        return builder.ToString();
    }

    internal static string QuoteWindowsArgument(string value)
    {
        if (value.Length == 0)
        {
            return "\"\"";
        }

        if (!value.Any(static character => char.IsWhiteSpace(character) || character == '"'))
        {
            return value;
        }

        StringBuilder builder = new();
        builder.Append('"');
        int backslashes = 0;
        foreach (char character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1);
                builder.Append('"');
                backslashes = 0;
                continue;
            }

            builder.Append('\\', backslashes);
            backslashes = 0;
            builder.Append(character);
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    internal sealed record WindowsSandboxRuntimeLayout(
        string RuntimeDir,
        string ProfileDir,
        string TempDir,
        string RoamingDir,
        string LocalAppDataDir,
        string DocumentsDir,
        string DesktopDir,
        string NpmCacheDir,
        string CorepackHomeDir,
        string WindowsPowerShellModulesDir,
        string PowerShellModulesDir,
        IReadOnlyList<string> WritableDirectories);
}
