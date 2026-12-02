using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Application.Planning;
using StemCode.Application.Tools;
using StemCode.Application.Tools.Models;
using StemCode.Application.Utilities;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StemCode.Application.Permissions;

internal sealed class ToolPermissionEvaluator
{
    private static readonly HashSet<string> MemoryWriteActions = new(
        ["save", "edit", "delete", "write", "update", "append"],
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> WorkspaceMetadataRoots = new(
        [".git", ".stemcode"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IComputerAccessSettings? _computerAccessSettings;
    private readonly MemorySettings _memorySettings;
    private readonly PermissionSettings _settings;
    private readonly IWorkspaceRootProvider _workspaceRootProvider;

    public ToolPermissionEvaluator(
        IWorkspaceRootProvider workspaceRootProvider,
        PermissionSettings settings,
        MemorySettings? memorySettings = null,
        IComputerAccessSettings? computerAccessSettings = null)
    {
        _workspaceRootProvider = workspaceRootProvider;
        _settings = settings;
        _memorySettings = memorySettings ?? new MemorySettings();
        _computerAccessSettings = computerAccessSettings;
    }

    public PermissionEvaluationResult Evaluate(
        ToolPermissionPolicy permissionPolicy,
        PermissionEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(permissionPolicy);
        ArgumentNullException.ThrowIfNull(context);

        PermissionEvaluationResult? profileResult = PlanningModePolicy.EvaluateProfileRestrictions(
            permissionPolicy,
            context.ToolExecutionContext);
        if (profileResult is not null)
        {
            return profileResult;
        }

        PermissionEvaluationResult? planningModeResult = PlanningModePolicy.EvaluateRestrictions(
            permissionPolicy,
            context.ToolExecutionContext);
        if (planningModeResult is not null)
        {
            return planningModeResult;
        }

        PermissionEvaluationResult? sandboxModeResult = EvaluateSandboxModeRestrictions(
            permissionPolicy,
            context.ToolExecutionContext);
        if (sandboxModeResult is not null)
        {
            return sandboxModeResult;
        }

        string workspaceRoot = Path.GetFullPath(_workspaceRootProvider.GetWorkspaceRoot());
        List<string> subjects = [];
        List<string> dynamicToolTags = [];

        bool isComputerTool = context.ToolExecutionContext.ToolName is AgentToolNames.ComputerScreen or AgentToolNames.ComputerInput;
        if (isComputerTool)
        {
            if (!ComputerDesktopToolSupport.IsEnabled(_computerAccessSettings, context.ToolExecutionContext.Session.WorkspacePath))
                return PermissionEvaluationResult.Denied("computer_disabled", "Desktop access is disabled. Use /computer enable project or /computer enable global.");
            AddSubject(subjects, context.ToolExecutionContext.Arguments.GetRawText());
        }

        foreach (FilePathPermissionRule rule in permissionPolicy.FilePaths)
        {
            PermissionEvaluationResult result = EvaluateFilePathRule(
                context.ToolExecutionContext,
                workspaceRoot,
                rule,
                subjects);

            if (!result.IsAllowed)
            {
                return result;
            }
        }

        PermissionEvaluationResult? destructiveDeleteResult = EvaluateDestructiveWorkspaceDeletion(
            permissionPolicy,
            context.ToolExecutionContext,
            workspaceRoot);
        if (destructiveDeleteResult is not null)
        {
            return destructiveDeleteResult;
        }

        if (permissionPolicy.Patch is not null)
        {
            PermissionEvaluationResult patchResult = EvaluatePatchPolicy(
                context.ToolExecutionContext,
                workspaceRoot,
                permissionPolicy.Patch,
                subjects);

            if (!patchResult.IsAllowed)
            {
                return patchResult;
            }
        }

        if (permissionPolicy.Shell is not null)
        {
            PermissionEvaluationResult shellResult = EvaluateShellPolicy(
                context,
                permissionPolicy.Shell,
                subjects,
                dynamicToolTags);

            if (!shellResult.IsAllowed)
            {
                return shellResult;
            }
        }

        if (permissionPolicy.WebRequest is not null)
        {
            AddWebRequestSubject(
                context.ToolExecutionContext,
                permissionPolicy.WebRequest,
                subjects);
        }

        AddMemoryWriteTagIfNeeded(
            permissionPolicy,
            context.ToolExecutionContext,
            subjects,
            dynamicToolTags);

        PermissionRequestDescriptor request = CreateRequestDescriptor(
            context.ToolExecutionContext,
            permissionPolicy,
            subjects,
            dynamicToolTags);

        PermissionEvaluationResult? memoryResult = EvaluateMemoryPolicy(
            permissionPolicy,
            context,
            request);
        if (memoryResult is not null)
        {
            return memoryResult;
        }

        if (permissionPolicy.BypassUserPermissionRules)
        {
            return PermissionEvaluationResult.Allowed(
                PermissionMode.Allow,
                request);
        }

        bool sandboxEscalationRequested = subjects.Contains(
            ShellCommandSandboxArguments.SandboxEscalationSubject,
            StringComparer.OrdinalIgnoreCase);
        PermissionMode effectiveMode = DetermineEffectiveMode(
            request,
            context.ToolExecutionContext.Session.PermissionOverrides,
            GetFallbackMode(permissionPolicy.ApprovalMode, sandboxEscalationRequested));

        // Keep ordinary automatic approval enabled. Desktop inspection may use it, but
        // screenshots and live input retain their individual consent boundary.
        bool automaticInspection = isComputerTool && _settings.AutoApproveAllTools &&
            context.ToolExecutionContext.ToolName == AgentToolNames.ComputerScreen &&
            context.ToolExecutionContext.Arguments.ValueKind == JsonValueKind.Object &&
            context.ToolExecutionContext.Arguments.EnumerateObject().Count() == 1 &&
            context.ToolExecutionContext.Arguments.TryGetProperty("action", out JsonElement action) &&
            action.ValueKind == JsonValueKind.String && action.GetString() == "inspect";
        if (isComputerTool && effectiveMode != PermissionMode.Deny && !automaticInspection)
            effectiveMode = PermissionMode.Ask;

        return effectiveMode switch
        {
            PermissionMode.Allow => PermissionEvaluationResult.Allowed(
                effectiveMode,
                request),
            PermissionMode.Deny => PermissionEvaluationResult.Denied(
                "permission_policy_denied",
                BuildDecisionMessage(request, "denied"),
                effectiveMode,
                request),
            PermissionMode.Ask when !context.ApprovalGranted => PermissionEvaluationResult.RequiresApproval(
                "permission_approval_required",
                BuildDecisionMessage(request, "requires approval for"),
                effectiveMode,
                request),
            _ => PermissionEvaluationResult.Allowed(
                effectiveMode,
                request)
        };
    }

    private PermissionMode DetermineEffectiveMode(
        PermissionRequestDescriptor request,
        IReadOnlyList<PermissionRule> overrides,
        PermissionMode fallbackMode)
    {
        PermissionRule[] rules = (_settings.Rules ?? [])
            .Concat(overrides ?? [])
            .ToArray();

        if (request.Subjects.Count == 0)
        {
            return DetermineModeForSubject(
                request,
                subject: null,
                rules,
                fallbackMode);
        }

        PermissionMode effectiveMode = PermissionMode.Allow;
        foreach (string subject in request.Subjects)
        {
            PermissionMode subjectMode = DetermineModeForSubject(
                request,
                subject,
                rules,
                fallbackMode);

            if (GetSeverity(subjectMode) > GetSeverity(effectiveMode))
            {
                effectiveMode = subjectMode;
            }
        }

        return effectiveMode;
    }

    private static PermissionMode DetermineModeForSubject(
        PermissionRequestDescriptor request,
        string? subject,
        IReadOnlyList<PermissionRule> rules,
        PermissionMode fallbackMode)
    {
        PermissionMode mode = fallbackMode;

        foreach (PermissionRule rule in rules)
        {
            if (!MatchesTool(rule, request))
            {
                continue;
            }

            if (rule.Patterns.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(subject))
                {
                    continue;
                }

                if (!rule.Patterns.Any(pattern => MatchesPattern(subject!, pattern)))
                {
                    continue;
                }
            }

            mode = rule.Mode;
        }

        return mode;
    }

    private static bool MatchesTool(
        PermissionRule rule,
        PermissionRequestDescriptor request)
    {
        if (rule.Tools.Length == 0)
        {
            return true;
        }

        foreach (string pattern in rule.Tools)
        {
            if (MatchesPattern(request.ToolName, pattern) ||
                MatchesPattern(request.ToolKind, pattern) ||
                request.ToolTags.Any(tag => MatchesPattern(tag, pattern)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesPattern(
        string value,
        string pattern)
    {
        string normalizedValue = NormalizePatternValue(value);
        string normalizedPattern = NormalizePatternValue(pattern);

        string regexPattern = "^" +
                              Regex.Escape(normalizedPattern)
                                  .Replace("\\*\\*", ".*", StringComparison.Ordinal)
                                  .Replace("\\*", ".*", StringComparison.Ordinal)
                                  .Replace("\\?", ".", StringComparison.Ordinal) +
                              "$";

        return Regex.IsMatch(
            normalizedValue,
            regexPattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string NormalizePatternValue(string value)
    {
        return value
            .Trim()
            .Replace('\\', '/');
    }

    private static int GetSeverity(PermissionMode mode)
    {
        return mode switch
        {
            PermissionMode.Allow => 1,
            PermissionMode.Ask => 2,
            PermissionMode.Deny => 3,
            _ => 0
        };
    }

    private PermissionMode GetFallbackMode(
        ToolApprovalMode approvalMode,
        bool sandboxEscalationRequested)
    {
        PermissionMode fallbackMode = approvalMode == ToolApprovalMode.RequireApproval
            ? PermissionMode.Ask
            : PermissionMode.Allow;

        if (sandboxEscalationRequested &&
            _settings.SandboxMode != ToolSandboxMode.DangerFullAccess &&
            GetSeverity(fallbackMode) < GetSeverity(PermissionMode.Ask))
        {
            return PermissionMode.Ask;
        }

        return fallbackMode;
    }

    private static PermissionRequestDescriptor CreateRequestDescriptor(
        ToolExecutionContext context,
        ToolPermissionPolicy permissionPolicy,
        IReadOnlyList<string> subjects,
        IReadOnlyList<string>? dynamicToolTags = null)
    {
        List<string> tags = [];
        foreach (string tag in permissionPolicy.ToolTags ?? [])
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            string normalizedTag = tag.Trim();
            if (!tags.Contains(normalizedTag, StringComparer.OrdinalIgnoreCase))
            {
                tags.Add(normalizedTag);
            }
        }

        foreach (string tag in dynamicToolTags ?? [])
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            string normalizedTag = tag.Trim();
            if (!tags.Contains(normalizedTag, StringComparer.OrdinalIgnoreCase))
            {
                tags.Add(normalizedTag);
            }
        }

        if (!tags.Contains(context.ToolName, StringComparer.OrdinalIgnoreCase))
        {
            tags.Add(context.ToolName);
        }

        string toolKind = tags.Count == 0
            ? context.ToolName
            : tags[0];

        return new PermissionRequestDescriptor(
            context.ToolName,
            toolKind,
            tags,
            subjects);
    }

    private static string BuildDecisionMessage(
        PermissionRequestDescriptor request,
        string verb)
    {
        return PermissionRequestDisplayFormatter.BuildDecisionMessage(request, verb);
    }

    private PermissionEvaluationResult? EvaluateSandboxModeRestrictions(
        ToolPermissionPolicy permissionPolicy,
        ToolExecutionContext context)
    {
        if (_settings.SandboxMode != ToolSandboxMode.ReadOnly)
        {
            return null;
        }

        if (PlanningModePolicy.IsWriteLikeTool(permissionPolicy))
        {
            PermissionRequestDescriptor request = CreateRequestDescriptor(
                context,
                permissionPolicy,
                []);

            return PermissionEvaluationResult.Denied(
                "sandbox_readonly_write_blocked",
                $"The configured sandbox mode is read-only. Tool '{context.ToolName}' cannot modify files unless the sandbox mode is changed.",
                PermissionMode.Deny,
                request);
        }

        if (permissionPolicy.Shell is not null &&
            ToolArguments.TryGetNonEmptyString(
                context.Arguments,
                permissionPolicy.Shell.CommandArgumentName,
                out string? commandText) &&
            !PlanningModePolicy.IsSafeInspectionShellCommand(
                ShellCommandText.NormalizeCommandText(commandText!),
                out string denialReason) &&
            !ShellRequestsSandboxEscalation(context, permissionPolicy.Shell))
        {
            PermissionRequestDescriptor request = CreateRequestDescriptor(
                context,
                permissionPolicy,
                [ShellCommandText.NormalizeCommandText(commandText!)]);

            return PermissionEvaluationResult.Denied(
                "sandbox_readonly_shell_blocked",
                $"The configured sandbox mode is read-only. {denialReason}",
                PermissionMode.Deny,
                request);
        }

        return null;
    }

    private static bool ShellRequestsSandboxEscalation(
        ToolExecutionContext context,
        ShellCommandPermissionPolicy shellPolicy)
    {
        return ShellCommandSandboxArguments.TryGetSandboxPermissions(
                   context.Arguments,
                   shellPolicy.SandboxPermissionsArgumentName,
                   out ShellCommandSandboxPermissions sandboxPermissions,
                   out _) &&
               sandboxPermissions == ShellCommandSandboxPermissions.RequireEscalated;
    }

    private PermissionEvaluationResult EvaluateFilePathRule(
        ToolExecutionContext context,
        string workspaceRoot,
        FilePathPermissionRule rule,
        List<string> subjects)
    {
        if (!ToolArguments.TryGetNonEmptyString(context.Arguments, rule.ArgumentName, out string? requestedPath))
        {
            return PermissionEvaluationResult.Allowed();
        }

        string sessionRelativePath;
        string candidatePath;
        try
        {
            sessionRelativePath = context.Session.ResolvePathFromWorkingDirectory(requestedPath!);
            candidatePath = WorkspacePath.Resolve(workspaceRoot, sessionRelativePath);
        }
        catch (InvalidOperationException)
        {
            return PermissionEvaluationResult.Denied(
                "path_outside_workspace",
                $"Tool '{context.ToolName}' cannot use path '{requestedPath}' because it resolves outside the current workspace.");
        }

        bool isAllowed = rule.AllowedRoots.Any(allowedRoot =>
        {
            string allowedPath = WorkspacePath.Resolve(workspaceRoot, allowedRoot);
            return WorkspacePath.IsSamePathOrDescendant(allowedPath, candidatePath);
        });

        if (!isAllowed)
        {
            string allowedRoots = string.Join(", ", rule.AllowedRoots);
            return PermissionEvaluationResult.Denied(
                "path_not_allowed",
                $"Tool '{context.ToolName}' was denied {rule.Kind.ToString().ToLowerInvariant()} access to '{requestedPath}'. Allowed roots: {allowedRoots}.");
        }

        subjects.Add(WorkspacePath.ToRelativePath(workspaceRoot, candidatePath));
        return PermissionEvaluationResult.Allowed();
    }

    private PermissionEvaluationResult EvaluatePatchPolicy(
        ToolExecutionContext context,
        string workspaceRoot,
        PatchPermissionPolicy patchPolicy,
        List<string> subjects)
    {
        if (!ToolArguments.TryGetNonEmptyString(context.Arguments, patchPolicy.PatchArgumentName, out string? patchText))
        {
            return PermissionEvaluationResult.Allowed();
        }

        foreach (string path in ExtractPatchPaths(patchText!))
        {
            string sessionRelativePath;
            string candidatePath;
            try
            {
                sessionRelativePath = context.Session.ResolvePathFromWorkingDirectory(path);
                candidatePath = WorkspacePath.Resolve(workspaceRoot, sessionRelativePath);
            }
            catch (InvalidOperationException)
            {
                return PermissionEvaluationResult.Denied(
                    "path_outside_workspace",
                    $"Tool '{context.ToolName}' cannot modify '{path}' because it resolves outside the current workspace.");
            }

            bool isAllowed = patchPolicy.AllowedRoots.Any(allowedRoot =>
            {
                string allowedPath = WorkspacePath.Resolve(workspaceRoot, allowedRoot);
                return WorkspacePath.IsSamePathOrDescendant(allowedPath, candidatePath);
            });

            if (!isAllowed)
            {
                string allowedRoots = string.Join(", ", patchPolicy.AllowedRoots);
                return PermissionEvaluationResult.Denied(
                    "path_not_allowed",
                    $"Tool '{context.ToolName}' was denied {patchPolicy.Kind.ToString().ToLowerInvariant()} access to '{path}'. Allowed roots: {allowedRoots}.");
            }

            subjects.Add(WorkspacePath.ToRelativePath(workspaceRoot, candidatePath));
        }

        return PermissionEvaluationResult.Allowed();
    }

    private PermissionEvaluationResult? EvaluateDestructiveWorkspaceDeletion(
        ToolPermissionPolicy permissionPolicy,
        ToolExecutionContext context,
        string workspaceRoot)
    {
        if (!string.Equals(context.ToolName, AgentToolNames.FileDelete, StringComparison.Ordinal) ||
            !ToolArguments.TryGetNonEmptyString(context.Arguments, "path", out string? requestedPath))
        {
            return null;
        }

        string sessionRelativePath;
        string candidatePath;
        try
        {
            sessionRelativePath = context.Session.ResolvePathFromWorkingDirectory(requestedPath!);
            candidatePath = WorkspacePath.Resolve(workspaceRoot, sessionRelativePath);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        if (!File.Exists(candidatePath) ||
            IsWorkspaceMetadataPath(workspaceRoot, candidatePath) ||
            !WouldDeleteLastProjectFile(workspaceRoot, candidatePath))
        {
            return null;
        }

        string relativePath = WorkspacePath.ToRelativePath(workspaceRoot, candidatePath);
        PermissionRequestDescriptor request = CreateRequestDescriptor(
            context,
            permissionPolicy,
            [relativePath]);

        return PermissionEvaluationResult.Denied(
            "workspace_wipe_blocked",
            $"Tool '{context.ToolName}' cannot delete '{requestedPath}' because it would remove the last non-metadata project file in the workspace. Refuse destructive workspace wipe requests and ask for a narrower target instead.",
            PermissionMode.Deny,
            request);
    }

    private static IReadOnlyList<string> ExtractPatchPaths(string patchText)
    {
        List<string> paths = [];

        foreach (string line in patchText
                     .Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string? path = line switch
            {
                _ when TryReadPatchHeaderPath(line, "*** Add File:", out string? headerPath) => headerPath,
                _ when TryReadPatchHeaderPath(line, "*** Delete File:", out string? headerPath) => headerPath,
                _ when TryReadPatchHeaderPath(line, "*** Update File:", out string? headerPath) => headerPath,
                _ when TryReadPatchHeaderPath(line, "*** Move to:", out string? headerPath) => headerPath,
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(path) &&
                !paths.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private static bool TryReadPatchHeaderPath(
        string line,
        string header,
        out string? path)
    {
        path = null;
        if (!line.StartsWith(header, StringComparison.Ordinal))
        {
            return false;
        }

        path = line[header.Length..].Trim();
        return !string.IsNullOrWhiteSpace(path);
    }

    private static bool WouldDeleteLastProjectFile(
        string workspaceRoot,
        string candidatePath)
    {
        string[] projectFiles = Directory.EnumerateFiles(
                workspaceRoot,
                "*",
                SearchOption.AllDirectories)
            .Where(path => !IsWorkspaceMetadataPath(workspaceRoot, path))
            .ToArray();

        return projectFiles.Length == 1 &&
               string.Equals(
                   Path.GetFullPath(projectFiles[0]),
                   Path.GetFullPath(candidatePath),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWorkspaceMetadataPath(
        string workspaceRoot,
        string path)
    {
        string relativePath = WorkspacePath.ToRelativePath(workspaceRoot, path);
        string[] segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 &&
               WorkspaceMetadataRoots.Contains(segments[0]);
    }

    private PermissionEvaluationResult EvaluateShellPolicy(
        PermissionEvaluationContext permissionContext,
        ShellCommandPermissionPolicy shellPolicy,
        List<string> subjects,
        List<string> dynamicToolTags)
    {
        ToolExecutionContext context = permissionContext.ToolExecutionContext;
        if (!ToolArguments.TryGetNonEmptyString(context.Arguments, shellPolicy.CommandArgumentName, out string? commandText))
        {
            return PermissionEvaluationResult.Allowed();
        }

        string normalizedCommandText = ShellCommandText.NormalizeCommandText(commandText!);
        if (!ShellCommandSandboxArguments.TryGetSandboxPermissions(
                context.Arguments,
                shellPolicy.SandboxPermissionsArgumentName,
                out ShellCommandSandboxPermissions sandboxPermissions,
                out string? invalidSandboxPermissions))
        {
            return PermissionEvaluationResult.Denied(
                "invalid_sandbox_permissions",
                $"Tool '{context.ToolName}' received invalid sandbox permission '{invalidSandboxPermissions}'. Expected 'use_default' or 'require_escalated'.");
        }

        bool requiresEscalation = sandboxPermissions == ShellCommandSandboxPermissions.RequireEscalated;
        if (requiresEscalation &&
            !ToolArguments.TryGetNonEmptyString(
                context.Arguments,
                shellPolicy.JustificationArgumentName,
                out _))
        {
            return PermissionEvaluationResult.Denied(
                "sandbox_justification_required",
                $"Tool '{context.ToolName}' requested escalated sandbox permissions without a justification.");
        }

        if (context.ExecutionPhase == ConversationExecutionPhase.Planning &&
            PlanningModePolicy.ShouldBypassShellPolicyForPlanningProbe(normalizedCommandText))
        {
            AddSubject(subjects, normalizedCommandText.Trim());
            AddSandboxEscalationSubjectIfNeeded(
                requiresEscalation,
                context,
                shellPolicy,
                subjects,
                dynamicToolTags);
            return PermissionEvaluationResult.Allowed();
        }

        IReadOnlyList<ShellCommandSegment> segments = ShellCommandText.ParseSegments(normalizedCommandText);
        if (segments.Count == 0)
        {
            return PermissionEvaluationResult.Denied(
                "invalid_shell_command",
                $"Tool '{context.ToolName}' did not receive a valid shell command.");
        }

        AddSubject(subjects, normalizedCommandText.Trim());
        AddSandboxEscalationSubjectIfNeeded(
            requiresEscalation,
            context,
            shellPolicy,
            subjects,
            dynamicToolTags);

        foreach (ShellCommandSegment segment in segments)
        {
            if (!ShellCommandText.TryGetCommandName(segment.CommandText, out _))
            {
                return PermissionEvaluationResult.Denied(
                    "invalid_shell_command",
                    $"Tool '{context.ToolName}' did not receive a valid shell command.");
            }

            AddSubject(subjects, segment.CommandText);
        }

        return PermissionEvaluationResult.Allowed();
    }

    private void AddSandboxEscalationSubjectIfNeeded(
        bool requiresEscalation,
        ToolExecutionContext context,
        ShellCommandPermissionPolicy shellPolicy,
        List<string> subjects,
        List<string> dynamicToolTags)
    {
        if (!requiresEscalation ||
            _settings.SandboxMode == ToolSandboxMode.DangerFullAccess)
        {
            return;
        }

        AddSubject(subjects, ShellCommandSandboxArguments.SandboxEscalationSubject);
        IReadOnlyList<string> prefixRule = ToolArguments.GetOptionalStringArray(
            context.Arguments,
            shellPolicy.PrefixRuleArgumentName);
        if (prefixRule.Count > 0)
        {
            AddSubject(subjects, string.Join(" ", prefixRule) + "*");
        }

        if (!dynamicToolTags.Contains("sandbox", StringComparer.OrdinalIgnoreCase))
        {
            dynamicToolTags.Add("sandbox");
        }
    }

    private PermissionEvaluationResult? EvaluateMemoryPolicy(
        ToolPermissionPolicy permissionPolicy,
        PermissionEvaluationContext context,
        PermissionRequestDescriptor request)
    {
        bool isMemoryTool = IsMemoryTool(permissionPolicy, context.ToolExecutionContext);
        bool isMemoryWrite = request.ToolTags.Any(static tag =>
            string.Equals(tag, "memory_write", StringComparison.OrdinalIgnoreCase));
        if (!isMemoryTool && !isMemoryWrite)
        {
            return null;
        }

        if (_memorySettings.Disabled)
        {
            return PermissionEvaluationResult.Denied(
                "memory_disabled",
                "Memory is disabled by configuration.",
                PermissionMode.Deny,
                request);
        }

        if (!isMemoryWrite)
        {
            return null;
        }

        string action = GetMemoryWriteAction(context.ToolExecutionContext);
        PermissionEvaluationResult? repoMemoryRestriction = EvaluateRepoMemoryWriteRestriction(
            context.ToolExecutionContext,
            request);
        if (repoMemoryRestriction is not null)
        {
            return repoMemoryRestriction;
        }

        if (_settings.MemoryWrite is not null)
        {
            return EvaluateConfiguredMemoryWritePolicy(
                _settings.MemoryWrite.Value,
                context,
                request,
                action);
        }

        bool requiresApproval =
            _memorySettings.RequireApprovalForWrites ||
            !_memorySettings.AllowAutoManualLessons;
        if (!requiresApproval || context.ApprovalGranted)
        {
            return null;
        }

        return PermissionEvaluationResult.RequiresApproval(
            "memory_write_approval_required",
            $"Tool '{context.ToolExecutionContext.ToolName}' requires approval before it can {action} memory.",
            PermissionMode.Ask,
            request);
    }

    private PermissionEvaluationResult? EvaluateRepoMemoryWriteRestriction(
        ToolExecutionContext context,
        PermissionRequestDescriptor request)
    {
        if (!string.Equals(context.ToolName, AgentToolNames.RepoMemory, StringComparison.Ordinal))
        {
            return null;
        }

        if (context.ExecutionPhase == ConversationExecutionPhase.Planning)
        {
            return PermissionEvaluationResult.Denied(
                "planning_phase_memory_write_blocked",
                "The automatic planning phase cannot write repo memory. Use repo_memory writes only during execution.",
                PermissionMode.Deny,
                request);
        }

        if (context.Session.AgentProfile.PermissionIntent.EditMode == AgentProfileEditMode.ReadOnly)
        {
            return PermissionEvaluationResult.Denied(
                "profile_readonly_memory_write_blocked",
                $"Agent profile '{context.Session.AgentProfile.Name}' is read-only and cannot write repo memory.",
                PermissionMode.Deny,
                request);
        }

        if (_settings.SandboxMode == ToolSandboxMode.ReadOnly)
        {
            return PermissionEvaluationResult.Denied(
                "sandbox_readonly_memory_write_blocked",
                "The configured sandbox mode is read-only. Tool 'repo_memory' cannot write repo memory unless the sandbox mode is changed.",
                PermissionMode.Deny,
                request);
        }

        return null;
    }

    private static PermissionEvaluationResult? EvaluateConfiguredMemoryWritePolicy(
        PermissionMode mode,
        PermissionEvaluationContext context,
        PermissionRequestDescriptor request,
        string action)
    {
        return mode switch
        {
            PermissionMode.Allow => null,
            PermissionMode.Deny => PermissionEvaluationResult.Denied(
                "memory_write_denied",
                $"Tool '{context.ToolExecutionContext.ToolName}' is denied permission to {action} memory.",
                PermissionMode.Deny,
                request),
            PermissionMode.Ask when !context.ApprovalGranted => PermissionEvaluationResult.RequiresApproval(
                "memory_write_approval_required",
                $"Tool '{context.ToolExecutionContext.ToolName}' requires approval before it can {action} memory.",
                PermissionMode.Ask,
                request),
            _ => null
        };
    }

    private static bool IsMemoryTool(
        ToolPermissionPolicy permissionPolicy,
        ToolExecutionContext context)
    {
        return string.Equals(context.ToolName, AgentToolNames.LessonMemory, StringComparison.Ordinal) ||
            (permissionPolicy.ToolTags ?? [])
                .Any(static tag => string.Equals(tag, "memory", StringComparison.OrdinalIgnoreCase));
    }

    private static void AddMemoryWriteTagIfNeeded(
        ToolPermissionPolicy permissionPolicy,
        ToolExecutionContext context,
        IReadOnlyList<string> subjects,
        List<string> dynamicToolTags)
    {
        bool memoryToolWrite = IsMemoryTool(permissionPolicy, context) &&
            IsMemoryWriteAction(context);
        bool repoMemoryFileWrite = PlanningModePolicy.IsWriteLikeTool(permissionPolicy) &&
            subjects.Any(RepoMemoryDocuments.IsMemoryPath);

        if (!memoryToolWrite && !repoMemoryFileWrite)
        {
            return;
        }

        if (!dynamicToolTags.Contains("memory_write", StringComparer.OrdinalIgnoreCase))
        {
            dynamicToolTags.Add("memory_write");
        }
    }

    private static bool IsMemoryWriteAction(ToolExecutionContext context)
    {
        return ToolArguments.TryGetNonEmptyString(context.Arguments, "action", out string? action) &&
            MemoryWriteActions.Contains(action!);
    }

    private static string GetMemoryWriteAction(ToolExecutionContext context)
    {
        return ToolArguments.TryGetNonEmptyString(context.Arguments, "action", out string? action) &&
               MemoryWriteActions.Contains(action!)
            ? action!.Trim().ToLowerInvariant()
            : "write";
    }

    private static void AddSubject(
        List<string> subjects,
        string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return;
        }

        string normalizedSubject = subject.Trim();
        if (!subjects.Contains(normalizedSubject, StringComparer.OrdinalIgnoreCase))
        {
            subjects.Add(normalizedSubject);
        }
    }

    private static void AddWebRequestSubject(
        ToolExecutionContext context,
        WebRequestPermissionPolicy webRequestPolicy,
        List<string> subjects)
    {
        if (context.Arguments.TryGetProperty(webRequestPolicy.RequestArgumentName, out JsonElement requestElement))
        {
            AddWebRequestSubjects(requestElement, subjects);
        }
        else if (string.Equals(context.ToolName, AgentToolNames.WebSearch, StringComparison.OrdinalIgnoreCase))
        {
            AddWebRequestSubjects(context.Arguments, subjects);
        }
    }

    private static void AddWebRequestSubjects(
        JsonElement element,
        List<string> subjects)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                if (!string.IsNullOrWhiteSpace(element.GetString()))
                {
                    AddSubject(subjects, element.GetString()!);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    AddWebRequestSubjects(item, subjects);
                }

                break;

            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (IsWebRequestSubjectProperty(property.Name))
                    {
                        AddWebRequestSubjects(property.Value, subjects);
                    }
                }

                break;
        }
    }

    private static bool IsWebRequestSubjectProperty(string propertyName)
    {
        return propertyName switch
        {
            "q" or
            "ref_id" or
            "location" or
            "ticker" or
            "utc_offset" or
            "league" or
            "team" or
            "opponent" or
            "date_from" or
            "date_to" => true,
            _ => false
        };
    }

}
