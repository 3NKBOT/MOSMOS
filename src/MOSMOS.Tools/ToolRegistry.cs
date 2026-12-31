using System.Text.Json;
using System.Text.RegularExpressions;
using MOSMOS.Core.Agents;
using MOSMOS.Models;
using MOSMOS.Tools.Execution;
using MOSMOS.Tools.Web;
using MOSMOS.Tools.Subagents;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Tools;

/// <summary>
/// Extensible registry of tools and the agent's <see cref="IToolDispatcher"/>. Names are unique and validated at
/// construction time; argument validation and execution failures become structured results the model can react to.
/// </summary>
public sealed partial class ToolRegistry : IToolDispatcher
{
    private readonly IReadOnlyList<ITool> _tools;
    private readonly IReadOnlyList<ToolDefinition> _definitions;
    private readonly Dictionary<string, ITool> _byName;
    private readonly ILogger<ToolRegistry> _logger;

    public ToolRegistry(IEnumerable<ITool> tools, ILogger<ToolRegistry> logger)
    {
        ArgumentNullException.ThrowIfNull(tools);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var registered = new List<ITool>();
        var byName = new Dictionary<string, ITool>(StringComparer.OrdinalIgnoreCase);

        foreach (var tool in tools)
        {
            if (tool is null)
            {
                throw new InvalidOperationException("A null tool was supplied to the tool registry.");
            }

            var definition = tool.Definition
                ?? throw new InvalidOperationException($"Tool '{tool.GetType().Name}' has no definition.");

            if (string.IsNullOrWhiteSpace(definition.Name) || !ToolNamePattern().IsMatch(definition.Name))
            {
                throw new InvalidOperationException(
                    $"Tool name '{definition.Name}' is invalid. Use lowercase snake_case (letters, digits, underscores), starting with a letter.");
            }

            if (string.IsNullOrWhiteSpace(definition.Description))
            {
                throw new InvalidOperationException($"Tool '{definition.Name}' must have a non-empty description.");
            }

            ValidateSchema(definition);

            if (!byName.TryAdd(definition.Name, tool))
            {
                throw new InvalidOperationException($"More than one tool is registered with the name '{definition.Name}'.");
            }

            registered.Add(tool);
        }

        _tools = registered.OrderBy(tool => tool.Definition.Name, StringComparer.Ordinal).ToList();
        _definitions = _tools.Select(tool => tool.Definition).ToList();
        _byName = byName;
    }

    public IReadOnlyList<ToolDefinition> GetTools() => _tools
        .Where(tool => (tool is not IInternetTool internet || internet.IsEnabled) &&
                       (tool is not IConditionalTool conditional || conditional.IsEnabled))
        .Select(tool => tool.Definition).ToArray();

    public ToolCallValidation Validate(ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);

        var name = call.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return ToolCallValidation.Invalid("invalid_tool_call", "The tool call does not include a tool name.");
        }

        if (!_byName.TryGetValue(name, out var tool))
        {
            var available = _definitions.Count == 0
                ? "(none)"
                : string.Join(", ", _definitions.Select(definition => definition.Name));
            return ToolCallValidation.Invalid(
                "unknown_tool",
                $"Tool '{name}' is not registered. Available tools: {available}.");
        }

        if (tool is IInternetTool internet && !internet.IsEnabled)
        {
            return ToolCallValidation.Invalid("internet_disabled", "Internet access is disabled in Settings.");
        }
        if (tool is IConditionalTool conditional && !conditional.IsEnabled)
            return ToolCallValidation.Invalid("disabled", "This tool is disabled in Settings.");

        var validation = tool.ValidateArguments(call.ArgumentsJson);
        if (!validation.IsValid)
        {
            return ToolCallValidation.Invalid(
                "invalid_arguments",
                $"Invalid arguments for tool '{tool.Definition.Name}': {validation.ErrorMessage}");
        }

        return ToolCallValidation.Valid;
    }

    public async Task<ToolResult> DispatchAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        var validation = Validate(call);
        if (!validation.IsValid)
        {
            var errorCode = validation.ErrorCode ?? "invalid_tool_call";
            var errorMessage = validation.ErrorMessage ?? "The tool call was rejected.";
            _logger.LogWarning("Tool call {ToolName} ({ToolCallId}) was rejected: {Error}", call.Name, call.Id, errorMessage);
            return ToolResult.Fail(errorCode, errorMessage);
        }

        var name = call.Name.Trim();
        var tool = _byName[name];
        var canonicalCall = string.Equals(call.Name, tool.Definition.Name, StringComparison.Ordinal)
            ? call
            : call with { Name = tool.Definition.Name };

        _logger.LogInformation(
            "Dispatching tool {ToolName} ({ToolCallId}) in workspace {WorkspaceRoot}.",
            canonicalCall.Name,
            canonicalCall.Id,
            context.WorkspaceRoot);

        var policy = context.PermissionPolicy ?? ToolPermissionPolicy.Default;
        var targets = ExtractPermissionTargets(canonicalCall.ArgumentsJson, context.WorkspaceRoot);
        var permission = ToolPermissionEvaluator.Evaluate(
            policy,
            canonicalCall.Name,
            targets.Path,
            targets.CommandName,
            targets.CommandLine);

        if (permission.Verdict == ToolPermissionVerdict.Deny)
        {
            var reason = permission.Reason ?? $"Permission denied for tool '{canonicalCall.Name}'.";
            _logger.LogWarning(
                "Tool {ToolName} ({ToolCallId}) was denied by policy [{Code}]: {Reason}",
                canonicalCall.Name,
                canonicalCall.Id,
                permission.Code,
                reason);
            return ToolResult.Fail(permission.Code, reason);
        }

        if (permission.Verdict == ToolPermissionVerdict.Ask
            && !ToolPermissionCatalog.IsSelfApproving(canonicalCall.Name))
        {
            var approval = await RequestGenericApprovalAsync(canonicalCall, targets.Path, context, cancellationToken)
                .ConfigureAwait(false);
            if (!approval.Approved)
            {
                var reason = approval.Reason ?? $"Tool '{canonicalCall.Name}' was not approved by the user.";
                _logger.LogInformation(
                    "Tool {ToolName} ({ToolCallId}) was not approved: {Reason}",
                    canonicalCall.Name,
                    canonicalCall.Id,
                    reason);
                return ToolResult.Fail("approval_denied", reason);
            }
        }

        var executionContext = context with { PermissionDecision = permission };

        try
        {
            var result = await tool
                .ExecuteAsync(new ToolInvocation(canonicalCall, executionContext), cancellationToken)
                .ConfigureAwait(false);
            _logger.LogInformation(
                "Tool {ToolName} ({ToolCallId}) returned {Status}: {Summary}",
                canonicalCall.Name,
                canonicalCall.Id,
                result.Success ? "success" : $"failure [{result.ErrorCode}]",
                result.Summary);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Tool {ToolName} ({ToolCallId}) was cancelled.", canonicalCall.Name, canonicalCall.Id);
            throw;
        }
        catch (Exception ex)
        {
            // ToolBase maps expected failures; this is a last-resort guard for implementations that bypass it.
            _logger.LogError(ex, "Tool {ToolName} ({ToolCallId}) threw an unhandled exception.", canonicalCall.Name, canonicalCall.Id);
            return ToolResult.Fail(
                "tool_exception",
                $"Tool '{canonicalCall.Name}' failed unexpectedly: {ex.Message}");
        }
    }

    private static async Task<ToolApprovalDecision> RequestGenericApprovalAsync(
        ToolCall call,
        string? relativePath,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (context.ApprovalHandler is null)
        {
            return ToolApprovalDecision.Deny(
                "No approval handler is available, so this operation is denied by default.");
        }

        var request = new ToolApprovalRequest
        {
            ToolName = call.Name,
            Operation = DescribeOperation(call.Name),
            Path = relativePath ?? ".",
            Details = $"Tool: {call.Name}\nArguments: {Clip(call.ArgumentsJson, 600)}",
        };

        try
        {
            return await context.ApprovalHandler(request, cancellationToken).ConfigureAwait(false)
                ?? ToolApprovalDecision.Deny("The approval handler returned no decision.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolApprovalDecision.Deny($"The approval request failed: {ex.Message}");
        }
    }

    private static string DescribeOperation(string toolName) => toolName switch
    {
        "create_file" => "Create file",
        "write_file" => "Write file",
        "edit_file" => "Edit file",
        "replace_text" => "Replace text in file",
        "apply_patch" => "Apply edits to files",
        "build_project" => "Build project",
        "run_tests" => "Run project tests",
        "job_start" => "Start background job",
        "job_output" => "Read background job output",
        "job_stop" => "Stop background job",
        "activate_window" => "Activate desktop window",
        "mouse_click" => "Click on the screen",
        "type_text" => "Type text on the desktop",
        "key_press" => "Press keys on the desktop",
        _ => $"Run {toolName}",
    };

    private static PermissionTargets ExtractPermissionTargets(string? argumentsJson, string workspaceRoot)
    {
        string? relativePath = null;
        string? commandName = null;
        string? commandLine = null;

        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new PermissionTargets(null, null, null);
            }

            var pathPropertyValue = TryGetStringProperty(document.RootElement, "path")
                ?? TryGetStringProperty(document.RootElement, "target")
                ?? TryGetStringProperty(document.RootElement, "working_directory")
                ?? TryGetFirstEditPath(document.RootElement);
            if (!string.IsNullOrWhiteSpace(pathPropertyValue))
            {
                relativePath = GetRelativePath(pathPropertyValue, workspaceRoot);
            }

            if (document.RootElement.TryGetProperty("command", out var commandProperty)
                && commandProperty.ValueKind == JsonValueKind.String)
            {
                var rawCommand = commandProperty.GetString();
                var rawArguments = document.RootElement.TryGetProperty("arguments", out var argsProperty)
                    && argsProperty.ValueKind == JsonValueKind.String
                        ? argsProperty.GetString()
                        : null;
                if (!string.IsNullOrWhiteSpace(rawCommand)
                    && RunCommandInvocationParser.TryParse(rawCommand, rawArguments, out var invocation, out _)
                    && invocation is not null)
                {
                    commandName = invocation.Executable;
                    commandLine = invocation.CommandLine;
                }
                else
                {
                    commandName = rawCommand?.Trim();
                    commandLine = ((commandName ?? string.Empty) +
                        (string.IsNullOrWhiteSpace(rawArguments) ? string.Empty : " " + rawArguments.Trim())).Trim();
                }
            }
        }
        catch (JsonException)
        {
            // Validation rejects malformed JSON before policy evaluation; keep the policy conservative if called directly.
        }

        return new PermissionTargets(relativePath, commandName, commandLine);
    }

    private static string? TryGetStringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? TryGetFirstEditPath(JsonElement root)
    {
        if (!root.TryGetProperty("edits", out var edits)
            || edits.ValueKind != JsonValueKind.Array
            || edits.GetArrayLength() == 0
            || edits[0].ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return TryGetStringProperty(edits[0], "path") ?? TryGetStringProperty(edits[0], "file_path");
    }

    private static string? GetRelativePath(string? rawPath, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(workspaceRoot) && Path.IsPathFullyQualified(workspaceRoot))
            {
                var full = Path.IsPathRooted(rawPath)
                    ? Path.GetFullPath(rawPath)
                    : Path.GetFullPath(Path.Combine(workspaceRoot, rawPath));
                var relative = Path.GetRelativePath(workspaceRoot, full);
                if (relative != "." && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    return ToolPermissionEvaluator.NormalizeRelativePath(relative);
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Fall through to the raw lexical value; the tool's resolver rejects invalid paths.
        }

        return ToolPermissionEvaluator.NormalizeRelativePath(rawPath);
    }

    private static string Clip(string? text, int max)
    {
        var value = text ?? string.Empty;
        return value.Length <= max ? value : value[..max] + "…";
    }

    private readonly record struct PermissionTargets(string? Path, string? CommandName, string? CommandLine);

    private static void ValidateSchema(ToolDefinition definition)
    {
        try
        {
            using var document = JsonDocument.Parse(definition.ParametersSchemaJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    $"Tool '{definition.Name}' parameter schema must be a JSON object.");
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Tool '{definition.Name}' parameter schema is not valid JSON: {ex.Message}",
                ex);
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolNamePattern();
}
